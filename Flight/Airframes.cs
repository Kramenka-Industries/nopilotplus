using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using Newtonsoft.Json;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// How an AI pilot should fight in a given airframe, worked out from the airframe's numbers rather than by name,
    /// so modded aircraft are flown sensibly without anyone tuning them. Two sources, best first:
    /// 1. Measured: BepInEx/config/NoPilotPlus/airframe-profiles.json (written by the survey tool, same shape as the
    ///    reference mod's store, so an existing survey can be reused).
    /// 2. Estimated: static stats read off the live aircraft with coefficients fitted to the measured vanilla fleet.
    /// </summary>
    internal sealed class AirframeProfile
    {
        // Static (read from the aircraft)
        public string Key, Name;
        public float Mass, Thrust, ThrustToWeight, WingArea, WingLoading, CornerSpeed, MaxSpeed, GLimit;
        public bool Vectoring, Propeller, RelaxedStability;
        public int Guns;
        public float MissileRange, AntiAir;
        public float AlphaLimit = 25f, FbwGLimit = 9f, FbwRollRate = 6f;

        // Measured by the survey (0 = not measured)
        public bool Measured;
        public float SustainedTurn, PeakTurn, TurnBleed, Accel, RollRate, SlowPitch, PeakG, MaxTurnAoA;
        public bool Departs;

        // True once the aircraft's weapon stations were populated when the profile was read (not stored in the survey)
        public bool WeaponsKnown;

        // Derived tactics
        public string Style = "balanced";
        public float HuntRateScale = 1f;
        public float EnergyFloor = 0.55f;
        public bool ExtendAndReengage;
        public float BreakEarly;
        public bool PostStallSuits = true;
        public bool JoustAverse;
        public string Notes = "";

        /// <summary>Set (with a reason) on a hand-entered profile: its Vectoring and AlphaLimit override the live read.</summary>
        public string HandSet;
    }

    internal static class Profiles
    {
        private sealed class Store
        {
            public string Note, Surveyed;
            public float TurnFighterThreshold, FleetAccel;
            public Coefficients Coefficients;
            public List<AirframeProfile> Airframes;
        }

        internal sealed class Coefficients
        {
            public float TurnBase = 13.60f, TurnPerTW = 0.13f, TurnPerWL = 0.0350f, TurnPerAlpha = 0.213f, TurnVectoring = 0.20f;
            public float BleedBase = 3.24f, BleedPerTW = 1.52f;
            public float AccelPerTW = 4.78f, AccelDrag = 0.87f;
            public float RollBase = 230f, RollPerWL = 0.564f;
        }

        private static readonly Dictionary<string, AirframeProfile> Cache = new Dictionary<string, AirframeProfile>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<AircraftDefinition, bool> VectoringCache = new Dictionary<AircraftDefinition, bool>();
        private static readonly HashSet<string> Logged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, AirframeProfile> _measured;
        private static bool _storeChecked;
        private static Coefficients _coef = new Coefficients();

        /// <summary>Sustained turn rate (deg/s) marking a turn fighter: fleet median x 1.1 (reference survey).</summary>
        internal static float TurnFighterThreshold = 14.5f;

        /// <summary>Median level acceleration at corner speed of the surveyed fleet (m/s per second).</summary>
        internal static float FleetAccel = 6.5f;

        internal static string StorePath => Path.Combine(Paths.ConfigPath, "NoPilotPlus", "airframe-profiles.json");

        internal static void ResetCache()
        {
            Cache.Clear();
            Logged.Clear();
            _measured = null;
            _storeChecked = false;
            _coef = new Coefficients();
        }

        /// <summary>
        /// The profile for a live AI aircraft. Measured beats estimated; derived tactics are attached.
        /// Returns null only when the aircraft has no definition.
        /// </summary>
        internal static AirframeProfile For(Aircraft a)
        {
            if (a == null || a.definition == null) return null;
            string key = Key(a.definition);
            // The loadout may still be initialising when the profile is first asked for (empty weapon stations): cache
            // it, but re-read once the weapons arrive so the style is not fixed from missing data.
            if (Cache.TryGetValue(key, out var cached))
            {
                if (cached.WeaponsKnown || a.weaponStations == null || a.weaponStations.Count == 0) return cached;
                Cache.Remove(key);
            }
            var p = ReadStatic(a);
            LoadMeasured();
            if (_measured != null && _measured.TryGetValue(key, out var m) && m != null && m.Measured)
            {
                p.Measured = true;
                p.SustainedTurn = m.SustainedTurn;
                p.PeakTurn = m.PeakTurn;
                p.TurnBleed = m.TurnBleed;
                p.Accel = m.Accel;
                p.RollRate = m.RollRate;
                p.SlowPitch = m.SlowPitch;
                p.PeakG = m.PeakG;
                p.MaxTurnAoA = m.MaxTurnAoA;
                p.Departs = m.Departs;
                if (!string.IsNullOrEmpty(m.HandSet))
                {
                    p.HandSet = m.HandSet;
                    p.Vectoring = m.Vectoring;
                    if (m.AlphaLimit > 0f) p.AlphaLimit = m.AlphaLimit;
                }
            }
            else
            {
                Estimate(p);
            }
            Derive(p);
            p.WeaponsKnown = a.weaponStations != null && a.weaponStations.Count > 0;
            Cache[key] = p;
            if (Logged.Add(key))
                Plugin.Log.LogInfo($"Airframe profile {p.Name}: {(p.HandSet != null ? "hand-set" : p.Measured ? "measured" : "estimated")} {p.Style}; " +
                                   $"turn {p.SustainedTurn:0.0} deg/s, bleed {p.TurnBleed:0.0} m/s2, accel {p.Accel:0.0} m/s2, roll {p.RollRate:0} deg/s, " +
                                   $"T/W {p.ThrustToWeight:0.00}, wing load {p.WingLoading:0} kg/m2. {p.Notes}");
            return p;
        }

        internal static string Key(AircraftDefinition d) => string.IsNullOrEmpty(d.jsonKey) ? d.name : d.jsonKey;

        // ---- static stats --------------------------------------------------------------------------

        internal static AirframeProfile ReadStatic(Aircraft a)
        {
            var d = a.definition;
            var ps = a.GetAircraftParameters();
            var p = new AirframeProfile
            {
                Key = Key(d),
                Name = string.IsNullOrEmpty(d.unitName) ? d.name : d.unitName,
                CornerSpeed = ps != null && ps.cornerSpeed > 20f ? ps.cornerSpeed : 150f,
                MaxSpeed = ps != null && ps.maxSpeed > 20f ? ps.maxSpeed : 300f,
                GLimit = ps != null && ps.aircraftGLimit > 1f ? ps.aircraftGLimit : 9f,
                Vectoring = HasThrustVectoring(d, a),
                AntiAir = d.roleIdentity.antiAir,
                RelaxedStability = Api.HasRelaxedStability(a),
            };
            try
            {
                float mass = 0f, area = 0f;
                if (a.partLookup != null)
                {
                    for (int i = 0; i < a.partLookup.Count; i++)
                    {
                        var part = a.partLookup[i];
                        if (part == null) continue;
                        mass += part.mass;
                        if (part is AeroPart aero) area += aero.WingArea;
                    }
                }
                if (d.mass > 0f) mass = d.mass;
                if (mass <= 0f && a.rb != null) mass = a.rb.mass;
                p.Mass = mass;
                p.WingArea = area;

                float thrust = 0f;
                if (a.GetMaxThrust(out float shipThrust) && shipThrust > 0f) thrust = shipThrust;
                if (thrust <= 0f && a.engines != null)
                {
                    for (int i = 0; i < a.engines.Count; i++)
                    {
                        var engine = a.engines[i];
                        if (engine != null) thrust += Mathf.Max(0f, engine.GetMaxThrust());
                    }
                }
                if (thrust <= 0f && a.GetMaxPower(out float power) && power > 0f)
                {
                    // Propeller aircraft report shaft power: use the thrust it gives at corner speed (~80% efficiency).
                    thrust = power * 0.8f / Mathf.Max(60f, p.CornerSpeed);
                    p.Propeller = true;
                }
                p.Thrust = thrust;
                p.ThrustToWeight = mass > 0f ? thrust / (mass * 9.81f) : 0f;
                p.WingLoading = area > 0f ? mass / area : 0f;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Airframe profile: could not read {p.Name}'s mass/thrust: {ex.Message}");
            }
            try
            {
                var fbw = Api.FlyByWire(a);
                if (fbw != null && fbw.Enabled)
                {
                    float alpha = Api.AlphaLimit(fbw);
                    if (alpha > 5f) p.AlphaLimit = alpha;
                    float g = Api.GLimit(fbw);
                    if (g > 1f) p.FbwGLimit = g;
                    float roll = Api.RollLimit(fbw);
                    if (roll > 0.5f) p.FbwRollRate = roll;
                }
            }
            catch { /* fly-by-wire limits are optional data */ }
            Api.Weapons(a, out int guns, out float missileRange);
            p.Guns = guns;
            p.MissileRange = missileRange;
            return p;
        }

        private static bool HasThrustVectoring(AircraftDefinition d, Aircraft live)
        {
            if (d == null) return false;
            if (VectoringCache.TryGetValue(d, out bool cached)) return cached;
            bool found = false;
            try
            {
                // Only engines vector thrust (Turbofan/Turbojet have a `thrustVectoring` Vector3 field): checking the
                // engine components instead of every MonoBehaviour on the prefab keeps the first profile read cheap.
                const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var engines = new List<Component>();
                if (live != null && live.engines != null)
                    for (int i = 0; i < live.engines.Count; i++)
                        if (live.engines[i] is Component c) engines.Add(c);
                if (engines.Count == 0 && d.unitPrefab != null)
                {
                    foreach (var e in d.unitPrefab.GetComponentsInChildren<IEngine>(true))
                        if (e is Component c) engines.Add(c);
                }
                foreach (var engine in engines)
                {
                    if (engine == null) continue;
                    var field = engine.GetType().GetField("thrustVectoring", Flags);
                    if (field == null || field.FieldType != typeof(Vector3)) continue;
                    var v = (Vector3)field.GetValue(engine);
                    if (Mathf.Abs(v.x) > 0.01f) { found = true; break; }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Thrust vectoring check failed for {d.unitName}: {ex.Message}");
            }
            VectoringCache[d] = found;
            return found;
        }

        // ---- estimator -----------------------------------------------------------------------------

        internal static void Estimate(AirframeProfile p)
        {
            float tw = p.ThrustToWeight > 0f ? p.ThrustToWeight : 0.7f;
            float wl = p.WingLoading > 0f ? p.WingLoading : 400f;
            var c = _coef;
            p.SustainedTurn = Mathf.Clamp(c.TurnBase + c.TurnPerTW * tw - c.TurnPerWL * wl + c.TurnPerAlpha * p.AlphaLimit + (p.Vectoring ? c.TurnVectoring : 0f), 4f, 30f);
            p.PeakTurn = p.SustainedTurn * 1.35f;
            p.TurnBleed = Mathf.Clamp(c.BleedBase - c.BleedPerTW * tw, -5f, 25f);
            p.Accel = Mathf.Clamp(c.AccelPerTW * tw - c.AccelDrag, -3f, 20f);
            p.RollRate = Mathf.Clamp(c.RollBase - c.RollPerWL * wl, 60f, 300f);
            p.SlowPitch = p.Vectoring ? 100f : Mathf.Clamp(15f + 30f * tw, 20f, 60f);
            p.PeakG = Mathf.Min(p.GLimit * 1.4f, 14f);
        }

        // ---- tactics -------------------------------------------------------------------------------

        internal static void Derive(AirframeProfile p)
        {
            var notes = new List<string>();
            float thr = TurnFighterThreshold, acc = FleetAccel;
            float energyRatio = p.TurnBleed / Mathf.Max(0.5f, p.Accel);
            bool fast = p.MaxSpeed > 0f && p.CornerSpeed > 0f && p.MaxSpeed > p.CornerSpeed * 2.6f;
            bool turner = p.SustainedTurn >= thr || p.Vectoring && p.SustainedTurn >= thr * 0.85f;
            bool poorTurner = p.SustainedTurn < thr * 0.9f;
            p.ExtendAndReengage = false;

            if (p.AntiAir < 0.25f && p.Guns == 0 && p.MissileRange <= 0f)
            {
                p.Style = "striker";
                p.HuntRateScale = 0.6f;
                p.EnergyFloor = 0.75f;
                p.ExtendAndReengage = true;
                notes.Add("Little air-to-air: fights only when forced, keeps its speed.");
            }
            else if (turner)
            {
                p.Style = "turn";
                p.HuntRateScale = 1f;
                p.EnergyFloor = 0.5f;
                notes.Add("Out-turns most jets: commits to the turning fight and guns.");
            }
            else if (fast && poorTurner && p.Accel >= acc * 0.9f)
            {
                p.Style = "interceptor";
                p.HuntRateScale = 0.7f;
                p.EnergyFloor = 0.75f;
                p.ExtendAndReengage = true;
                notes.Add("Fast, turns poorly: slashes with missiles, extends and comes back rather than turning.");
            }
            else if (poorTurner && p.Accel < acc * 0.6f)
            {
                p.Style = "heavy";
                p.HuntRateScale = 0.75f;
                p.EnergyFloor = 0.72f;
                p.ExtendAndReengage = true;
                notes.Add("Neither turns nor accelerates well: missile shots and slashing passes, never a turning fight.");
            }
            else if (poorTurner || energyRatio > 1.4f)
            {
                p.Style = "energy";
                p.HuntRateScale = 0.85f;
                p.EnergyFloor = 0.68f;
                p.ExtendAndReengage = true;
                notes.Add("Accelerates better than it turns: boom and zoom, never let it get slow.");
            }
            else
            {
                p.Style = "balanced";
                p.HuntRateScale = 0.95f;
                p.EnergyFloor = 0.55f;
                notes.Add("Balanced: turns when it pays, holds energy otherwise.");
            }

            p.BreakEarly = p.RollRate < 100f ? 0.6f : p.RollRate < 150f ? 0.3f : 0f;
            if (p.BreakEarly > 0f) notes.Add($"Slow roll: starts missile breaks {p.BreakEarly:0.0} s earlier.");
            p.JoustAverse = p.Style == "energy" || p.Style == "heavy" || p.Style == "striker" || (!p.Vectoring && p.AlphaLimit <= 15f);
            if (p.JoustAverse) notes.Add("Avoids missile jousts: shoots first if it can, then cranks off the bandit's nose.");
            p.PostStallSuits = p.Vectoring || (p.SlowPitch >= 45f && p.ThrustToWeight >= 0.8f);
            if (!p.PostStallSuits) notes.Add("Weak low-speed pitch: no post-stall showpieces.");
            if (p.Departs || (p.RelaxedStability && !p.Measured))
            {
                p.PostStallSuits = false;
                p.HuntRateScale *= 0.85f;
                p.EnergyFloor = Mathf.Max(p.EnergyFloor, 0.65f);
                notes.Add(p.Departs
                    ? $"Departs past {p.AlphaLimit:0} deg AoA (reached {p.MaxTurnAoA:0} in the survey): no post-stall, pulls stay inside the limit."
                    : "Relaxed-stability design: no post-stall, pulls stay inside the AoA limit.");
            }
            float cap = HuntAoACap(p, false);
            notes.Add($"Pulls to {cap:0} deg AoA in a fight (fly-by-wire limit {p.AlphaLimit:0}).");
            p.Notes = string.Join(" ", notes);
        }

        /// <summary>AoA cap for a hard fight pull: FBW limit plus a margin (more for vectoring, less for departure-prone jets).</summary>
        internal static float HuntAoACap(AirframeProfile p, bool snapShot)
        {
            float limit = p?.AlphaLimit ?? 25f;
            float margin = p != null && p.Vectoring ? 15f : 4f;
            if (snapShot) margin += 6f;
            if (p != null && (p.Departs || (p.RelaxedStability && !p.Measured))) margin = snapShot ? 2f : -2f;
            return Mathf.Max(limit + margin, 14f);
        }

        // ---- measured store ------------------------------------------------------------------------

        private static void LoadMeasured()
        {
            if (_storeChecked) return;
            _storeChecked = true;
            _measured = new Dictionary<string, AirframeProfile>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(StorePath)) return;
                var file = JsonConvert.DeserializeObject<Store>(File.ReadAllText(StorePath));
                if (file == null) return;
                if (file.Airframes != null)
                {
                    foreach (var p in file.Airframes)
                        if (p != null && !string.IsNullOrEmpty(p.Key)) _measured[p.Key] = p;
                }
                if (file.TurnFighterThreshold > 0f) TurnFighterThreshold = file.TurnFighterThreshold;
                if (file.FleetAccel > 0f) FleetAccel = file.FleetAccel;
                if (file.Coefficients != null) _coef = file.Coefficients;
                Plugin.Log.LogInfo($"Airframe profiles: {_measured.Count} measured airframe(s) loaded from {StorePath}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Airframe profiles: could not read " + StorePath + ": " + ex.Message);
            }
        }

        /// <summary>Writes a measured survey, replacing the store or merging into it (partial surveys keep the rest).</summary>
        internal static void Save(List<AirframeProfile> measured, bool merge)
        {
            string path = StorePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Paths.ConfigPath);
            var all = new List<AirframeProfile>(measured ?? new List<AirframeProfile>());
            Store old = null;
            if (merge && File.Exists(path))
            {
                try { old = JsonConvert.DeserializeObject<Store>(File.ReadAllText(path)); }
                catch { old = null; }
                if (old?.Airframes != null)
                    all.AddRange(old.Airframes.Where(o => o != null && all.All(m => !string.Equals(m.Key, o.Key, StringComparison.OrdinalIgnoreCase))));
            }
            var store = new Store
            {
                Note = "Measured by No Pilot Plus's flight-test survey. A pilot flies any airframe listed here from these numbers; anything else is estimated from its stats with the coefficients below.",
                Surveyed = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                TurnFighterThreshold = old != null && old.TurnFighterThreshold > 0f ? old.TurnFighterThreshold : TurnFighterThreshold,
                FleetAccel = old != null && old.FleetAccel > 0f ? old.FleetAccel : FleetAccel,
                Coefficients = old?.Coefficients ?? _coef,
                Airframes = all.OrderBy(p => p.Name).ToList(),
            };
            File.WriteAllText(path, JsonConvert.SerializeObject(store, Formatting.Indented));
            ResetCache();
        }

        // ---- survey results -----------------------------------------------------------------------

        /// <summary>
        /// Stores the results of a flight-test survey: estimates any unmeasured airframe, derives tactics for all,
        /// refits the estimator and fleet thresholds from a complete survey (a partial one keeps the existing fit),
        /// and writes the measured profiles (merged when partial).
        /// </summary>
        internal static void SaveSurvey(List<AirframeProfile> results, bool partial, Action<string> log)
        {
            var good = results.Where(r => r.Measured && r.Mass > 0f && r.Thrust > 0f && r.WingArea > 0f && r.CornerSpeed >= 60f).ToList();
            if (!partial && good.Count > 0)
            {
                Fit(good, log);
                var turns = good.Select(r => r.SustainedTurn).OrderBy(x => x).ToList();
                var accels = good.Select(r => r.Accel).OrderBy(x => x).ToList();
                TurnFighterThreshold = turns[turns.Count / 2] * 1.1f;
                FleetAccel = accels[accels.Count / 2];
            }
            foreach (var r in results)
            {
                if (!r.Measured) Estimate(r);
                Derive(r);
                log?.Invoke($"survey: {r.Name}: {r.Style}. {r.Notes}");
            }
            Save(results.Where(r => r.Measured).ToList(), partial);
            log?.Invoke(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "survey: saved {0} measured profiles to {1}{2}; turn-fighter threshold {3:0.0} deg/s, fleet accel {4:0.0} m/s2",
                results.Count(r => r.Measured), StorePath, partial ? " (merged)" : "", TurnFighterThreshold, FleetAccel));
        }

        /// <summary>Least-squares fits of the estimator against the measured fleet (only with enough points).</summary>
        internal static void Fit(List<AirframeProfile> fleet, Action<string> log)
        {
            if (fleet.Count < 7)
            {
                log?.Invoke($"survey: only {fleet.Count} complete measurements; keeping the default estimator coefficients");
                return;
            }
            var c = _coef;
            var turn = Solve(fleet.Select(r => new[] { 1f, r.ThrustToWeight, r.WingLoading, r.Vectoring ? 1f : 0f, r.AlphaLimit }).ToList(),
                             fleet.Select(r => r.SustainedTurn).ToList());
            if (turn != null)
            {
                c.TurnBase = turn[0];
                c.TurnPerTW = turn[1];
                c.TurnPerWL = -turn[2];
                c.TurnVectoring = turn[3];
                c.TurnPerAlpha = turn[4];
            }
            var bleed = Solve(fleet.Select(r => new[] { 1f, r.ThrustToWeight }).ToList(), fleet.Select(r => r.TurnBleed).ToList());
            if (bleed != null) { c.BleedBase = bleed[0]; c.BleedPerTW = -bleed[1]; }
            var accel = Solve(fleet.Select(r => new[] { 1f, r.ThrustToWeight }).ToList(), fleet.Select(r => r.Accel).ToList());
            if (accel != null) { c.AccelDrag = -accel[0]; c.AccelPerTW = accel[1]; }
            var roll = Solve(fleet.Select(r => new[] { 1f, r.WingLoading }).ToList(), fleet.Select(r => r.RollRate).ToList());
            if (roll != null) { c.RollBase = roll[0]; c.RollPerWL = -roll[1]; }
            log?.Invoke(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "survey: fitted turn = {0:0.00} + {1:0.00} T/W - {2:0.0000} wingload + {3:0.00} vectoring + {10:0.000} alpha; bleed = {4:0.00} - {5:0.00} T/W; " +
                "accel = {6:0.00} T/W - {7:0.00}; roll = {8:0} - {9:0.000} wingload",
                c.TurnBase, c.TurnPerTW, c.TurnPerWL, c.TurnVectoring, c.BleedBase, c.BleedPerTW, c.AccelPerTW, c.AccelDrag, c.RollBase, c.RollPerWL, c.TurnPerAlpha));
        }

        /// <summary>Ordinary least squares via the normal equations; null if singular.</summary>
        private static float[] Solve(List<float[]> rows, List<float> y)
        {
            if (rows.Count == 0) return null;
            int n = rows[0].Length;
            var m = new double[n, n + 1];
            for (int r = 0; r < rows.Count; r++)
                for (int i = 0; i < n; i++)
                {
                    for (int j = 0; j < n; j++) m[i, j] += rows[r][i] * rows[r][j];
                    m[i, n] += rows[r][i] * y[r];
                }
            for (int i = 0; i < n; i++) m[i, i] += 1e-6; // a touch of ridge so a constant column (no vectoring in fleet) is safe
            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                for (int r = col + 1; r < n; r++) if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
                if (Math.Abs(m[pivot, col]) < 1e-9) return null;
                for (int j = 0; j <= n; j++) { double tmp = m[col, j]; m[col, j] = m[pivot, j]; m[pivot, j] = tmp; }
                for (int r = 0; r < n; r++)
                {
                    if (r == col) continue;
                    double f = m[r, col] / m[col, col];
                    for (int j = 0; j <= n; j++) m[r, j] -= f * m[col, j];
                }
            }
            var x = new float[n];
            for (int i = 0; i < n; i++) x[i] = (float)(m[i, n] / m[i, i]);
            return x;
        }
    }
}
