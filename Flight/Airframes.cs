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

        /// <summary>Speed the survey actually used for the corner-speed tests (0 for profiles written before it was recorded).</summary>
        public float CornerTested;

        /// <summary>Fixed g cap the survey used for the turn trial (reported in the CSV; not part of the stored flight model).</summary>
        [JsonIgnore] public float TurnCapG;

        /// <summary>Why a survey attempt was rejected (kept out of the store and reported in the survey CSV).</summary>
        [JsonIgnore] public string Issue;

        /// <summary>Attempts the survey needed (reported only).</summary>
        [JsonIgnore] public int Attempts;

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
            public string Fit;
            public float TurnFighterThreshold, FleetAccel;
            public Coefficients Coefficients;
            public List<AirframeProfile> Airframes;
        }

        internal sealed class Coefficients
        {
            public float TurnBase = 13.60f, TurnPerTW = 0.13f, TurnPerWL = 0.0350f, TurnPerAlpha = 0.213f, TurnVectoring = 0.20f;
            public float BleedBase = 3.24f, BleedPerTW = 1.52f;
            public float AccelPerTW = 4.78f, AccelDrag = 0.87f;
            // Roll: the legacy fit used wing loading only. The area/fly-by-wire terms are zero until a survey fit
            // adopts them, so old stores keep their existing formula.
            public float RollBase = 230f, RollPerWL = 0.564f;
            public float RollPerFbw, RollPerArea;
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
            if (_measured != null && _measured.TryGetValue(key, out var m) && m != null && m.Measured && Plausible(m, out _))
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
                p.CornerTested = m.CornerTested;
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
                if (thrust <= 0f)
                {
                    // Jets register in engineStates (Turbofan/Turbojet), propellers in engines (PropFan/ConstantSpeedProp).
                    if (a.engineStates != null)
                        for (int i = 0; i < a.engineStates.Count; i++)
                        {
                            var engine = a.engineStates[i];
                            if (engine != null) thrust += Mathf.Max(0f, engine.GetMaxThrust());
                        }
                    if (a.engines != null)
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
                if (live != null)
                {
                    if (live.engineStates != null)
                        for (int i = 0; i < live.engineStates.Count; i++)
                            if (live.engineStates[i] is Component c) engines.Add(c);
                    if (live.engines != null)
                        for (int i = 0; i < live.engines.Count; i++)
                            if (live.engines[i] is Component c) engines.Add(c);
                }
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
            float area = p.WingArea > 0f ? p.WingArea : 50f;
            float fbwRoll = p.FbwRollRate > 0.5f ? p.FbwRollRate : 6f;
            p.RollRate = Mathf.Clamp(c.RollBase + c.RollPerFbw * fbwRoll - c.RollPerArea * area - c.RollPerWL * wl, 15f, 320f);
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
                    {
                        if (p == null || string.IsNullOrEmpty(p.Key)) continue;
                        if (!p.Measured) continue;
                        if (!Plausible(p, out string why))
                        {
                            Plugin.Log.LogWarning($"Airframe profiles: ignoring implausible measured profile {p.Name} ({p.Key}): {why}.");
                            continue;
                        }
                        _measured[p.Key] = p;
                    }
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

        /// <summary>
        /// A measured profile must be physically usable before it is loaded, fitted or saved: the survey's failed
        /// trials and a corrupt or damaged run must never become a pilot's flight model. Departures and implausible
        /// accelerations, turn rates, roll rates or loads are rejected here.
        /// </summary>
        internal static bool Plausible(AirframeProfile p, out string why)
        {
            why = null;
            if (p == null) { why = "no profile"; return false; }
            if (p.Mass <= 0f || p.Thrust <= 0f || p.WingArea <= 0f) { why = "missing static stats (mass/thrust/wing area)"; return false; }
            if (p.CornerSpeed < 60f || p.MaxSpeed < 40f) { why = "corner/top speed missing"; return false; }
            if (!Finite(p.SustainedTurn) || !Finite(p.PeakTurn) || !Finite(p.TurnBleed) || !Finite(p.Accel) ||
                !Finite(p.RollRate) || !Finite(p.SlowPitch) || !Finite(p.PeakG) || !Finite(p.MaxTurnAoA))
            {
                why = "non-finite measurement";
                return false;
            }
            if (p.CornerTested > 0f && p.MaxSpeed > 0f && p.CornerTested > p.MaxSpeed * 1.01f) { why = $"tested at {p.CornerTested:0} m/s above max speed {p.MaxSpeed:0}"; return false; }
            if (p.SustainedTurn < 1f || p.SustainedTurn > 40f) { why = $"sustained turn {p.SustainedTurn:0.0} deg/s out of range"; return false; }
            if (p.PeakTurn < p.SustainedTurn * 0.85f || p.PeakTurn > 60f) { why = $"peak turn {p.PeakTurn:0.0} deg/s inconsistent with sustained {p.SustainedTurn:0.0}"; return false; }
            if (p.TurnBleed < -12f || p.TurnBleed > 30f) { why = $"turn bleed {p.TurnBleed:0.0} m/s2 out of range"; return false; }
            if (p.Accel < -6f || p.Accel > 25f) { why = $"accel {p.Accel:0.0} m/s2 implausible"; return false; }
            // The fly-by-wire roll limits go up to 10 rad/s (573 deg/s); anything below 600 is within the game's range.
            if (p.RollRate < 1f || p.RollRate > 600f) { why = $"roll rate {p.RollRate:0} deg/s out of range"; return false; }
            if (p.SlowPitch < 0f || p.SlowPitch > 300f) { why = $"slow pitch {p.SlowPitch:0} deg/s out of range"; return false; }
            if (p.Departs) { why = $"departed in the turn (AoA {p.MaxTurnAoA:0} vs limit {p.AlphaLimit:0})"; return false; }
            if (p.MaxTurnAoA > p.AlphaLimit + 15f) { why = $"AoA {p.MaxTurnAoA:0} ran past the limit {p.AlphaLimit:0}"; return false; }
            float gcap = p.GLimit > 1f ? p.GLimit : 9f;
            if (p.FbwGLimit > 1f) gcap = Mathf.Min(gcap, p.FbwGLimit);
            if (p.PeakG > gcap * 1.5f + 0.5f) { why = $"peak g {p.PeakG:0.0} above the airframe limit {gcap:0.0}"; return false; }
            if (p.PeakG < 0.3f) { why = "no positive g measured"; return false; }
            return true;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>
        /// Writes a measured survey: a full survey replaces the store but keeps an existing good entry for any
        /// airframe that was attempted and failed this time; a partial survey merges into the store.
        /// </summary>
        internal static void Save(List<AirframeProfile> measured, bool merge, IEnumerable<string> keepKeys = null, string fit = null)
        {
            string path = StorePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Paths.ConfigPath);
            var all = new List<AirframeProfile>(measured ?? new List<AirframeProfile>());
            Store old = null;
            if (File.Exists(path))
            {
                try { old = JsonConvert.DeserializeObject<Store>(File.ReadAllText(path)); }
                catch { old = null; }
            }
            if (old?.Airframes != null)
            {
                var keep = keepKeys != null ? new HashSet<string>(keepKeys, StringComparer.OrdinalIgnoreCase) : null;
                foreach (var o in old.Airframes)
                {
                    if (o == null || string.IsNullOrEmpty(o.Key)) continue;
                    if (all.Any(m => string.Equals(m.Key, o.Key, StringComparison.OrdinalIgnoreCase))) continue;
                    if (merge || (keep != null && keep.Contains(o.Key) && o.Measured && Plausible(o, out _)))
                        all.Add(o);
                }
            }
            var store = new Store
            {
                Note = "Measured by No Pilot Plus's flight-test survey. A pilot flies any airframe listed here from these numbers; anything else is estimated from its stats with the coefficients below.",
                Surveyed = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                Fit = fit ?? (old != null ? old.Fit : null),
                TurnFighterThreshold = merge && old != null && old.TurnFighterThreshold > 0f ? old.TurnFighterThreshold : TurnFighterThreshold,
                FleetAccel = merge && old != null && old.FleetAccel > 0f ? old.FleetAccel : FleetAccel,
                Coefficients = merge && old?.Coefficients != null ? old.Coefficients : _coef,
                Airframes = all.OrderBy(p => p.Name).ToList(),
            };
            File.WriteAllText(path, JsonConvert.SerializeObject(store, Formatting.Indented));
            ResetCache();
        }

        // ---- survey results -----------------------------------------------------------------------

        /// <summary>
        /// Stores the results of a flight-test survey: rejects and reports implausible trials, estimates any
        /// unmeasured airframe, derives tactics for all, refits the estimator and fleet thresholds from a complete
        /// survey's valid measurements only (a partial one keeps the existing fit), and writes the measured profiles.
        /// </summary>
        internal static void SaveSurvey(List<AirframeProfile> results, bool partial, Action<string> log)
        {
            LoadMeasured();
            foreach (var r in results)
            {
                if (r.Measured && !Plausible(r, out string why))
                {
                    r.Measured = false;
                    r.Issue = (string.IsNullOrEmpty(r.Issue) ? "" : r.Issue + "; ") + "rejected: " + why;
                    log?.Invoke($"survey: {r.Name}: measured result rejected: {why}");
                }
            }
            var good = results.Where(r => r.Measured).ToList();
            string fitSummary = null;
            if (!partial && good.Count >= 7)
            {
                // A full survey with enough valid measurements refits the estimator from the reference defaults (a
                // rejected model keeps the defaults, never an older store's possibly bad fit) and the fleet thresholds.
                Fit(good, log);
                var turns = good.Select(r => r.SustainedTurn).OrderBy(x => x).ToList();
                var accels = good.Select(r => r.Accel).OrderBy(x => x).ToList();
                TurnFighterThreshold = Median(turns) * 1.1f;
                FleetAccel = Median(accels);
                fitSummary = _lastFit;
            }
            else if (!partial)
            {
                log?.Invoke($"survey: only {good.Count} valid measurements; keeping the existing estimator and fleet thresholds");
            }
            foreach (var r in results)
            {
                if (r.Measured)
                {
                    Derive(r);
                    log?.Invoke($"survey: {r.Name}: {r.Style}. {r.Notes}");
                    continue;
                }
                // A failed or missing airframe keeps the trial's own numbers (for the CSV) and gets its tactics from
                // the estimate, made on a copy so the reported measurements are not overwritten by estimates.
                var est = CopyStatic(r);
                Estimate(est);
                Derive(est);
                r.Style = est.Style;
                r.HuntRateScale = est.HuntRateScale;
                r.EnergyFloor = est.EnergyFloor;
                r.ExtendAndReengage = est.ExtendAndReengage;
                r.BreakEarly = est.BreakEarly;
                r.PostStallSuits = est.PostStallSuits;
                r.JoustAverse = est.JoustAverse;
                r.Notes = est.Notes;
                log?.Invoke($"survey: {r.Name}: NOT MEASURED ({r.Issue}); estimated {r.Style}. {r.Notes}");
            }
            if (good.Count == 0)
            {
                log?.Invoke("survey: no valid measurements; the store was not changed");
                return;
            }
            var failedKeys = results.Where(r => !r.Measured && !string.IsNullOrEmpty(r.Key)).Select(r => r.Key).ToList();
            Save(good, partial, failedKeys, fitSummary);
            log?.Invoke(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "survey: saved {0} measured profiles to {1}{2} ({3} not measured); turn-fighter threshold {4:0.0} deg/s, fleet accel {5:0.0} m/s2",
                good.Count, StorePath, partial ? " (merged)" : "", results.Count - good.Count, TurnFighterThreshold, FleetAccel));
        }

        private static string _lastFit;

        /// <summary>A copy of an airframe's static and trial fields, for estimating tactics without touching the trial's numbers.</summary>
        private static AirframeProfile CopyStatic(AirframeProfile r)
        {
            return new AirframeProfile
            {
                Key = r.Key, Name = r.Name, Mass = r.Mass, Thrust = r.Thrust, ThrustToWeight = r.ThrustToWeight,
                WingArea = r.WingArea, WingLoading = r.WingLoading, CornerSpeed = r.CornerSpeed, MaxSpeed = r.MaxSpeed,
                GLimit = r.GLimit, Vectoring = r.Vectoring, Propeller = r.Propeller, RelaxedStability = r.RelaxedStability,
                Guns = r.Guns, MissileRange = r.MissileRange, AntiAir = r.AntiAir, AlphaLimit = r.AlphaLimit,
                FbwGLimit = r.FbwGLimit, FbwRollRate = r.FbwRollRate, Measured = false, Departs = r.Departs,
            };
        }

        private static float Median(List<float> sorted)
        {
            if (sorted == null || sorted.Count == 0) return 0f;
            int n = sorted.Count;
            return n % 2 == 1 ? sorted[n / 2] : 0.5f * (sorted[n / 2 - 1] + sorted[n / 2]);
        }

        /// <summary>
        /// Robust least-squares fits of the estimator against the valid measured fleet: each model is fitted with
        /// outlier trimming (residuals beyond 2.5 MAD and a per-model floor are dropped and the fit repeated), and
        /// adopted only when it explains enough of the fleet (minimum R2) and has plausible signs; otherwise that
        /// model keeps the reference-default coefficient. Only with enough valid measurements does the fit replace
        /// <see cref="_coef"/>; otherwise the current coefficients are kept untouched. Returns a summary for the store
        /// and the log (also kept in <see cref="_lastFit"/>).
        /// </summary>
        internal static string Fit(List<AirframeProfile> fleet, Action<string> log)
        {
            var summary = new System.Text.StringBuilder();
            if (fleet.Count < 7)
            {
                _lastFit = "n=" + fleet.Count + "; kept existing coefficients (too few valid measurements)";
                log?.Invoke($"survey: only {fleet.Count} valid measurements; keeping the existing estimator coefficients");
                return _lastFit;
            }
            // Fit into a candidate starting from the reference defaults; adopt it only once a model passed its test.
            var c = new Coefficients();
            float[] fit;

            // Sustained turn: base + T/W + wing loading + vectoring + AoA limit.
            fit = RobustSolve(fleet, r => new[] { 1f, r.ThrustToWeight, r.WingLoading, r.Vectoring ? 1f : 0f, r.AlphaLimit }, r => r.SustainedTurn, 1.5f, out float r2, out float rmse, out int n);
            bool ok = fit != null && r2 >= 0.20f && n >= 7 && fit[4] > 0.05f && fit[1] > -0.1f;
            if (ok)
            {
                c.TurnBase = fit[0]; c.TurnPerTW = fit[1]; c.TurnPerWL = -fit[2]; c.TurnVectoring = fit[3]; c.TurnPerAlpha = fit[4];
            }
            AppendFit(summary, log, "turn", n, r2, rmse, ok,
                string.Format(System.Globalization.CultureInfo.InvariantCulture, "turn = {0:0.00} + {1:0.00} T/W - {2:0.0000} wingload + {3:0.00} vectoring + {4:0.000} alpha",
                    c.TurnBase, c.TurnPerTW, c.TurnPerWL, c.TurnVectoring, c.TurnPerAlpha));

            // Turn bleed: base - T/W.
            fit = RobustSolve(fleet, r => new[] { 1f, r.ThrustToWeight }, r => r.TurnBleed, 2.0f, out r2, out rmse, out n);
            ok = fit != null && r2 >= 0.20f && n >= 7 && -fit[1] >= 0f;
            if (ok) { c.BleedBase = fit[0]; c.BleedPerTW = -fit[1]; }
            AppendFit(summary, log, "bleed", n, r2, rmse, ok,
                string.Format(System.Globalization.CultureInfo.InvariantCulture, "bleed = {0:0.00} - {1:0.00} T/W", c.BleedBase, c.BleedPerTW));

            // Level acceleration: T/W - drag.
            fit = RobustSolve(fleet, r => new[] { 1f, r.ThrustToWeight }, r => r.Accel, 1.5f, out r2, out rmse, out n);
            ok = fit != null && r2 >= 0.25f && n >= 7 && fit[1] > 0.2f;
            if (ok) { c.AccelDrag = -fit[0]; c.AccelPerTW = fit[1]; }
            AppendFit(summary, log, "accel", n, r2, rmse, ok,
                string.Format(System.Globalization.CultureInfo.InvariantCulture, "accel = {0:0.00} T/W - {1:0.00}", c.AccelPerTW, c.AccelDrag));

            // Roll rate: fly-by-wire roll limit and wing area explain the fleet far better than wing loading alone.
            fit = RobustSolve(fleet, r => new[] { 1f, r.FbwRollRate, r.WingArea }, r => r.RollRate, 40f, out r2, out rmse, out n);
            ok = fit != null && r2 >= 0.25f && n >= 7 && fit[1] > 0f && fit[2] < 0f;
            if (ok)
            {
                c.RollBase = fit[0]; c.RollPerFbw = fit[1]; c.RollPerArea = -fit[2]; c.RollPerWL = 0f;
            }
            AppendFit(summary, log, "roll", n, r2, rmse, ok,
                string.Format(System.Globalization.CultureInfo.InvariantCulture, "roll = {0:0} + {1:0.00} fbwRoll - {2:0.000} area - {3:0.000} wingload",
                    c.RollBase, c.RollPerFbw, c.RollPerArea, c.RollPerWL));

            _coef = c;
            _lastFit = summary.ToString();
            return _lastFit;
        }

        private static void AppendFit(System.Text.StringBuilder summary, Action<string> log, string name, int n, float r2, float rmse, bool accepted, string formula)
        {
            string line = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}: n={1} R2={2:0.00} rmse={3:0.00} {4}: {5}", name, n, r2, rmse, accepted ? "accepted" : "kept reference default", formula);
            summary.Append(line).Append("; ");
            log?.Invoke("survey: fit " + line);
        }

        /// <summary>
        /// Least squares with outlier trimming: fits, drops points farther than 2.5 x MAD (and a floor) from the
        /// fit, refits up to three times, and reports R2/RMSE on the kept points.
        /// </summary>
        private static float[] RobustSolve(List<AirframeProfile> fleet, Func<AirframeProfile, float[]> features,
            Func<AirframeProfile, float> target, float residualFloor, out float r2, out float rmse, out int used)
        {
            r2 = 0f; rmse = 0f; used = 0;
            var rows = new List<float[]>(); var y = new List<float>();
            for (int i = 0; i < fleet.Count; i++)
            {
                var row = features(fleet[i]); var v = target(fleet[i]);
                if (row == null || row.Any(x => !Finite(x)) || !Finite(v)) continue;
                rows.Add(row); y.Add(v);
            }
            if (rows.Count < 7) return null;
            var idx = Enumerable.Range(0, rows.Count).ToList();
            float[] coef = null;
            for (int pass = 0; pass < 3; pass++)
            {
                coef = Solve(idx.Select(i => rows[i]).ToList(), idx.Select(i => y[i]).ToList());
                if (coef == null) return null;
                var residual = idx.Select(i => Math.Abs(Predict(coef, rows[i]) - y[i])).ToList();
                var sorted = residual.OrderBy(x => x).ToList();
                float med = Median(sorted);
                float sigma = 1.4826f * med;
                float limit = Mathf.Max(2.5f * sigma, residualFloor);
                var keep = new List<int>();
                for (int k = 0; k < idx.Count; k++)
                    if (residual[k] <= limit) keep.Add(idx[k]);
                if (keep.Count == idx.Count || keep.Count < 6) break;
                idx = keep;
            }
            coef = Solve(idx.Select(i => rows[i]).ToList(), idx.Select(i => y[i]).ToList());
            if (coef == null) return null;
            used = idx.Count;
            var residuals = idx.Select(i => Predict(coef, rows[i]) - y[i]).ToList();
            rmse = Mathf.Sqrt((float)residuals.Sum(e => e * e) / Mathf.Max(1, residuals.Count));
            float mean = (float)y.Where((v, i) => idx.Contains(i)).Average();
            float ssTot = 0f, ssRes = 0f;
            for (int k = 0; k < idx.Count; k++)
            {
                float obs = y[idx[k]], err = residuals[k], d = obs - mean;
                ssTot += d * d; ssRes += err * err;
            }
            r2 = ssTot > 1e-6f ? 1f - ssRes / ssTot : 0f;
            return coef;
        }

        private static float Predict(float[] coef, float[] row)
        {
            float sum = 0f;
            for (int i = 0; i < coef.Length; i++) sum += coef[i] * row[i];
            return sum;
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
