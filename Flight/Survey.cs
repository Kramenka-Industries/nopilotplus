using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NoPilotPlus
{
    /// <summary>
    /// The flight-test survey (dev tool, launched with -nppSurvey; optional -nppOnly "Name,Name" and -nppOut dir):
    /// every installed fixed-wing airframe flies alone tens of km from a parked camera, with its AI pilot step and
    /// autopilot switched off, through the same tests under the mod's own rate controller:
    /// 1. accel: level at full throttle from corner speed for 5 s;
    /// 2. turn: from corner speed, banked ~80 deg to the FBW AoA limit for 8 s at full throttle: sustained and peak
    ///    turn rate, speed lost per second, peak g, highest AoA (departs if AoA ran away past the limit);
    /// 3. roll: full roll command for 1.5 s from 1.1x corner: peak roll rate;
    /// 4. slow pitch: full pitch-up for 1.5 s at half corner speed: peak pitch rate (post-stall authority).
    /// The results are written to BepInEx/config/NoPilotPlus/airframe-profiles.json (a full survey refits the
    /// estimator and fleet thresholds; -nppOnly merges into the store and keeps the fleet-wide numbers) and to a CSV
    /// in the output folder. The game quits when done.
    /// </summary>
    internal static class Survey
    {
        private static Aircraft _subject;
        private static Func<Aircraft, (Vector3 omega, float throttle)> _control;
        private static float _alpha = 25f, _prevAoa, _nextDiag;
        private static bool _verbose;
        private static bool _running;
        private static Action<string> _log;

        internal static bool IsSubject(Aircraft a) => a != null && a == _subject;
        internal static bool Running => _running;

        internal static void Apply(Harmony harmony)
        {
            Plugin.Patch("survey: autopilot off",
                AccessTools.Method(typeof(AutopilotPlane), nameof(AutopilotPlane.AutoAim), new[]
                {
                    typeof(GlobalPosition), typeof(bool), typeof(bool), typeof(bool),
                    typeof(float), typeof(float), typeof(bool), typeof(float), typeof(Vector3),
                }),
                prefix: nameof(AutoAimPrefix), owner: typeof(Survey));
            Plugin.Patch("survey: keep the test jet jointed",
                AccessTools.Method(typeof(Aircraft), "CheckPhysicsLod"),
                prefix: nameof(PhysicsLodPrefix), owner: typeof(Survey));
            Plugin.Patch("survey: pilot step off",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.Pilot_OnAeroInputsApplied)),
                prefix: nameof(PilotStepPrefix), owner: typeof(Survey));
        }

        private static bool AutoAimPrefix(AutopilotPlane __instance) => !IsSubject(__instance != null ? __instance.aircraft : null);

        /// <summary>
        /// The test jet stays in the game's full jointed physics (the model a locally simulated aircraft spawns with),
        /// and never switches: merging mid-flight leaves a wrong inertia tensor, and the speed resets move every
        /// part's body together, so no joint is loaded.
        /// </summary>
        private static bool PhysicsLodPrefix(Aircraft __instance)
        {
            if (!IsSubject(__instance)) return true;
            try { if (__instance.simplePhysics) __instance.SetComplexPhysics(); }
            catch (Exception ex) { Plugin.Log.LogWarning("survey: could not split the test jet: " + ex.Message); }
            return false;
        }

        /// <summary>The test jet's pilot step is skipped: no AI state writing the controls, and no g damage from the speed resets.</summary>
        private static bool PilotStepPrefix(Pilot __instance)
        {
            if (__instance == null || !IsSubject(__instance.aircraft)) return true;
            __instance.velocityPrev = Vector3.zero; // "no previous sample": no g spike when the step resumes
            return false;
        }

        private static void Log(string line)
        {
            Plugin.Log.LogInfo(line);
            _log?.Invoke(line);
        }

        // ---- launcher -------------------------------------------------------------------------------

        private static string Arg(string name, string fallback)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("-")) return args[i + 1];
                return "";
            }
            return fallback;
        }

        private static bool CommandLine => Environment.GetCommandLineArgs().Any(a => a.Equals("-nppSurvey", StringComparison.OrdinalIgnoreCase));

        /// <summary>Chosen either by the command line (-nppSurvey) or the [Survey] RunOnNextMission config toggle.</summary>
        internal static bool Requested => CommandLine || (Settings.SurveyRun != null && Settings.SurveyRun.Value);

        /// <summary>Waits for a single-player mission, runs the survey and quits the game.</summary>
        internal static IEnumerator Launch()
        {
            // A config-triggered survey turns itself off straight away so it cannot run twice.
            if (!CommandLine && Settings.SurveyRun != null && Settings.SurveyRun.Value)
            {
                Settings.SurveyRun.Value = false;
                try { Plugin.Instance.Config.Save(); } catch { /* still off for this session */ }
                Log("survey: started from config [Survey] RunOnNextMission (switch cleared).");
            }
            string outDir = Arg("-nppOut", "");
            if (outDir.Length == 0) outDir = Settings.SurveyOut != null && !string.IsNullOrEmpty(Settings.SurveyOut.Value)
                ? Settings.SurveyOut.Value : Path.Combine(Paths.GameRootPath, "NoPilotPlus-survey");
            string only = Arg("-nppOnly", "");
            if (only.Length == 0 && Settings.SurveyOnly != null) only = Settings.SurveyOnly.Value ?? "";
            Directory.CreateDirectory(outDir);
            string logPath = Path.Combine(outDir, "survey.log");
            try { File.WriteAllText(logPath, $"start {DateTime.Now:O}\n"); } catch { /* no file log */ }
            _log = line => { try { File.AppendAllText(logPath, line + "\n"); } catch { /* best effort */ } };
            Log($"survey: waiting for a single-player mission (out {outDir})");
            while (!(GameManager.gameState == GameState.SinglePlayer && MissionManager.IsRunning))
                yield return new WaitForSecondsRealtime(1f);
            Log("survey: mission loaded");
            yield return new WaitForSecondsRealtime(8f);

            bool noQuit = Environment.GetCommandLineArgs().Any(a => a.Equals("-nppNoQuit", StringComparison.OrdinalIgnoreCase)) ||
                          (Settings.SurveyNoQuit != null && Settings.SurveyNoQuit.Value);
            yield return Run(outDir, only);
            try { File.WriteAllText(Path.Combine(outDir, "ALL-DONE.txt"), DateTime.Now.ToString("O")); } catch { /* best effort */ }
            yield return new WaitForSecondsRealtime(1f);
            if (!noQuit) Application.Quit();
        }

        // ---- the survey -----------------------------------------------------------------------------

        private static IEnumerator Run(string outDir, string only)
        {
            List<AircraftDefinition> all;
            try
            {
                all = Encyclopedia.i.aircraft
                    .Where(a => a != null && a.unitPrefab != null && !(a.unitName ?? "?").StartsWith("?") &&
                                a.unitPrefab.GetComponentInChildren<HeloControlsFilter>(true) == null)
                    .Where(a => only.Length == 0 || only.Split(',').Any(o => o.Trim().Length > 0 &&
                        (a.unitName ?? "").IndexOf(o.Trim(), StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(a => a.unitName).ToList();
            }
            catch (Exception ex)
            {
                Log("survey: could not list airframes: " + ex.Message);
                yield break;
            }
            Log($"survey: {all.Count} fixed-wing airframe(s)");
            _verbose = only.Length > 0;
            FactionHQ hq = FirstHq();
            if (hq == null)
            {
                Log("survey: no faction HQ available; is a mission loaded?");
                yield break;
            }
            var park = new ParkedCamera();
            _running = true;
            Plugin.Instance.StartCoroutine(ControlLoop());
            var results = new List<AirframeProfile>();

            int i = 0;
            foreach (var def in all)
            {
                i++;
                try
                {
                    var cam = SceneSingleton<CameraStateManager>.i;
                    if (cam != null && cam.currentState != park) cam.SwitchState(park);
                }
                catch { /* camera optional */ }

                var pos = new GlobalPosition(-12000f + (i % 3) * 4000f, 5000f, -12000f + (i / 3 % 4) * 4000f);
                var rot = Quaternion.LookRotation(Vector3.forward, Vector3.up);
                Aircraft a = Spawn(def, hq, pos, rot, 200f);
                if (a == null)
                {
                    Log($"survey: {def.unitName}: spawn failed");
                    continue;
                }
                _subject = a;
                _control = Level;
                ForceComplex(a);
                yield return new WaitForSeconds(1f);
                if (a == null || a.disabled)
                {
                    Log($"survey: {def.unitName}: lost on spawn");
                    _subject = null;
                    continue;
                }
                ForceComplex(a);

                var p = Profiles.ReadStatic(a);
                float corner = Mathf.Max(60f, p.CornerSpeed);
                _alpha = p.AlphaLimit;

                // 1. Level acceleration from corner speed.
                _control = Level;
                SetSpeed(a, corner);
                yield return new WaitForSeconds(1f);
                float v0 = a.rb.linearVelocity.magnitude;
                for (int s = 0; s < 5; s++)
                {
                    if (_verbose && !Lost(a)) Log($"  {def.unitName} accel t{s}: {Diag(a)}");
                    yield return new WaitForSeconds(1f);
                }
                if (Lost(a)) { Log($"survey: {def.unitName}: lost in accel; {_lastSeen}"); _subject = null; continue; }
                p.Accel = (a.rb.linearVelocity.magnitude - v0) / 5f;

                // 2. Maximum sustained turn at the FBW AoA limit.
                SetSpeed(a, corner);
                _control = MaxTurn;
                float start = Time.time, lastHeading = Heading(a), peakRate = 0f, peakG = 0f;
                float sumRate = 0f, maxAoa = 0f;
                int samples = 0;
                _prevAoa = 0f;
                _nextDiag = 0f;
                while (Time.time - start < 8f)
                {
                    yield return new WaitForFixedUpdate();
                    if (Lost(a)) break;
                    float h = Heading(a);
                    float dh = Mathf.Abs(Mathf.DeltaAngle(lastHeading, h));
                    lastHeading = h;
                    float rate = dh / Time.fixedDeltaTime;
                    if (Time.time - start > 0.5f) peakRate = Mathf.Max(peakRate, rate);
                    if (Time.time - start > 2f) { sumRate += rate; samples++; }
                    if (Time.time - start > 0.5f) peakG = Mathf.Max(peakG, a.gForce);
                    maxAoa = Mathf.Max(maxAoa, _prevAoa);
                    if (_verbose && Time.time - start >= _nextDiag)
                    {
                        _nextDiag = Time.time - start + 1f;
                        Log($"  {def.unitName} turn: rate {rate:0.0} {Diag(a)}");
                    }
                }
                if (Lost(a)) { Log($"survey: {def.unitName}: lost in the turn; {_lastSeen}"); _subject = null; continue; }
                p.SustainedTurn = samples > 0 ? sumRate / samples : 0f;
                p.PeakTurn = peakRate;
                p.TurnBleed = (corner - a.rb.linearVelocity.magnitude) / 8f;
                p.PeakG = peakG;
                p.MaxTurnAoA = maxAoa;
                p.Departs = maxAoa > _alpha + 15f;
                if (p.Departs)
                {
                    var est = new AirframeProfile { ThrustToWeight = p.ThrustToWeight, WingLoading = p.WingLoading, AlphaLimit = p.AlphaLimit, Vectoring = p.Vectoring, GLimit = p.GLimit };
                    Profiles.Estimate(est);
                    Log($"survey: {def.unitName} departed in the turn (AoA {maxAoa:0} deg against a limit of {_alpha:0}); using the estimated turn {est.SustainedTurn:0.0} deg/s");
                    p.SustainedTurn = est.SustainedTurn;
                    p.PeakTurn = Mathf.Max(p.PeakTurn, est.PeakTurn);
                    p.TurnBleed = est.TurnBleed;
                }

                // 3. Roll rate.
                SetSpeed(a, corner * 1.1f);
                _control = Level;
                yield return new WaitForSeconds(1f);
                _control = Roll;
                float peakRoll = 0f;
                start = Time.time;
                _nextDiag = 0f;
                while (Time.time - start < 1.5f)
                {
                    yield return new WaitForFixedUpdate();
                    if (Lost(a)) break;
                    var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                    peakRoll = Mathf.Max(peakRoll, Mathf.Abs(rb.transform.InverseTransformDirection(rb.angularVelocity).z) * Mathf.Rad2Deg);
                    if (_verbose && Time.time - start >= _nextDiag)
                    {
                        _nextDiag = Time.time - start + 0.3f;
                        Log($"  {def.unitName} roll: {Diag(a)}");
                    }
                }
                if (Lost(a)) { Log($"survey: {def.unitName}: lost in the roll; {_lastSeen}"); _subject = null; continue; }
                p.RollRate = peakRoll;

                // 4. Low-speed pitch authority.
                _control = Level;
                SetSpeed(a, corner * 0.5f);
                yield return new WaitForSeconds(0.3f);
                _control = PitchUp;
                float peakPitch = 0f;
                start = Time.time;
                while (Time.time - start < 1.5f)
                {
                    yield return new WaitForFixedUpdate();
                    if (Lost(a)) break;
                    var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                    peakPitch = Mathf.Max(peakPitch, Mathf.Abs(rb.transform.InverseTransformDirection(rb.angularVelocity).x) * Mathf.Rad2Deg);
                }
                p.SlowPitch = peakPitch;
                p.Measured = !Lost(a) && p.SustainedTurn > 0f;

                _subject = null;
                _control = null;
                Despawn(a);
                results.Add(p);
                Log(string.Format(CultureInfo.InvariantCulture,
                    "survey: {0,-28} T/W {1:0.00}  wingload {2,4:0}  corner {3,3:0}  turn {4,4:0.0} (peak {5,4:0.0}) deg/s  bleed {6,5:0.0}  accel {7,5:0.0}  roll {8,3:0}  slowpitch {9,3:0}  peak g {10,4:0.0}  vec {11}  alpha {12:0} (max {14:0})  fbw g {13:0.0}{15}",
                    p.Name, p.ThrustToWeight, p.WingLoading, p.CornerSpeed, p.SustainedTurn, p.PeakTurn, p.TurnBleed, p.Accel, p.RollRate, p.SlowPitch, p.PeakG,
                    p.Vectoring, p.AlphaLimit, p.FbwGLimit, p.MaxTurnAoA, (p.RelaxedStability ? "  relaxed" : "") + (p.Departs ? "  DEPARTS" : "")));
                yield return new WaitForSeconds(0.5f);
            }

            _running = false;
            _subject = null;
            _control = null;
            bool partial = only.Length > 0;
            Profiles.SaveSurvey(results, partial, Log);
            try { WriteCsv(Path.Combine(outDir, "airframe-survey.csv"), results); } catch (Exception ex) { Log("survey: csv: " + ex.Message); }
        }

        // ---- test pilot -----------------------------------------------------------------------------

        private static IEnumerator ControlLoop()
        {
            while (_running)
            {
                yield return new WaitForFixedUpdate();
                var a = _subject;
                if (a == null || a.disabled || _control == null) continue;
                try
                {
                    var (omega, throttle) = _control(a);
                    Controller.ApplyRates(a, omega, throttle, 1f);
                }
                catch { /* the jet went away mid-step */ }
            }
        }

        private static (Vector3, float) Level(Aircraft a)
        {
            var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
            Vector3 flat = a.rb.linearVelocity;
            flat.y = 0f;
            flat = flat.sqrMagnitude > 1f ? flat.normalized : tr.forward;
            return (Api.Turn(tr.forward, flat, 2f, 1.5f) + Api.KeepUp(tr.forward, tr.up, 3f), 1f);
        }

        private static (Vector3, float) MaxTurn(Aircraft a)
        {
            var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
            Vector3 fwd = tr.forward;
            Vector3 level = Vector3.up - fwd * Vector3.Dot(Vector3.up, fwd);
            // Hold a banked turn to the right: steeper while climbing, shallower while sinking.
            float bank = Mathf.Clamp(78f + 0.8f * a.rb.linearVelocity.y, 40f, 89f);
            Vector3 wantUp = level.sqrMagnitude > 1e-4f ? Quaternion.AngleAxis(-bank, fwd) * level.normalized : tr.up;
            Vector3 roll = Api.Turn(tr.up, wantUp, 4f, 4f);
            roll = fwd * Vector3.Dot(roll, fwd);
            // Pull to just under the fly-by-wire AoA limit (the edge of a sustained turn): load-factor feed-forward,
            // then AoA error damped by AoA rate.
            Vector3 lv = tr.InverseTransformDirection(a.rb.linearVelocity);
            float aoa = Mathf.Atan2(-lv.y, lv.z) * Mathf.Rad2Deg;
            float aoaRate = (aoa - _prevAoa) / Time.fixedDeltaTime;
            _prevAoa = aoa;
            float want = Mathf.Max(12f, _alpha);
            float ff = Mathf.Max(0f, a.gForce) * 9.81f / Mathf.Max(30f, a.speed);
            float pull = Mathf.Clamp(ff + 0.05f * (want - aoa) - 0.02f * aoaRate, -1f, 3f);
            return (roll + tr.right * -pull, 1f);
        }

        private static (Vector3, float) Roll(Aircraft a)
        {
            var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
            return (tr.forward * -5f, 1f);
        }

        private static (Vector3, float) PitchUp(Aircraft a)
        {
            var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
            return (tr.right * -3f, 1f);
        }

        private static string Diag(Aircraft a)
        {
            try
            {
                var inp = a.GetInputs();
                float thrust = 0f;
                if (a.engines != null)
                    for (int i = 0; i < a.engines.Count; i++)
                        if (a.engines[i] != null) thrust += a.engines[i].GetThrust();
                var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                var tr = rb.transform;
                Vector3 lv = tr.InverseTransformDirection(a.rb.linearVelocity);
                Vector3 w = tr.InverseTransformDirection(rb.angularVelocity) * Mathf.Rad2Deg;
                return string.Format(CultureInfo.InvariantCulture,
                    "in p{0:0.00} r{1:0.00} y{2:0.00} t{3:0.00} | thrust {4:0} N ign {5} simple {6} | spd {7:0} vs {8:0} aoa {9:0.0} bank {10:0} | w {11:0},{12:0},{13:0} g {14:0.0}",
                    inp.pitch, inp.roll, inp.yaw, inp.throttle, thrust, a.Ignition, a.simplePhysics, a.speed, a.rb.linearVelocity.y,
                    Mathf.Atan2(-lv.y, lv.z) * Mathf.Rad2Deg,
                    Vector3.SignedAngle(Vector3.ProjectOnPlane(Vector3.up, tr.forward), tr.up, tr.forward), w.x, w.y, w.z, a.gForce);
            }
            catch (Exception ex) { return "diag failed: " + ex.Message; }
        }

        private static string _lastSeen = "";

        private static bool Lost(Aircraft a)
        {
            if (a == null || a.disabled) return true;
            try
            {
                _lastSeen = $"pilot {(a.pilots != null && a.pilots.Length > 0 && a.pilots[0] != null && a.pilots[0].currentState != null ? a.pilots[0].currentState.GetType().Name : "none")}, " +
                            $"{a.radarAlt:0} m radar alt, {a.speed * 3.6f:0} km/h, g {a.gForce:0.0}";
            }
            catch { _lastSeen = "lost"; }
            return false;
        }

        private static float Heading(Aircraft a)
        {
            Vector3 v = a.rb.linearVelocity;
            return Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;
        }

        /// <summary>Puts the jet level along its current heading at a given speed; every part's body gets the same velocity.</summary>
        private static void SetSpeed(Aircraft a, float speed)
        {
            Vector3 f = a.transform.forward;
            f.y = 0f;
            f = f.sqrMagnitude > 1e-4f ? f.normalized : Vector3.forward;
            var bodies = new HashSet<Rigidbody> { a.rb };
            if (a.partLookup != null)
                for (int i = 0; i < a.partLookup.Count; i++)
                {
                    var part = a.partLookup[i];
                    if (part != null && part.rb != null) bodies.Add(part.rb);
                }
            foreach (var rb in bodies)
            {
                if (rb == null) continue;
                rb.linearVelocity = f * speed;
                rb.angularVelocity = Vector3.zero;
            }
        }

        private static void ForceComplex(Aircraft a)
        {
            try { if (a.simplePhysics) a.SetComplexPhysics(); }
            catch (Exception ex) { Plugin.Log.LogWarning("survey: could not split the test jet: " + ex.Message); }
        }

        private static Aircraft Spawn(AircraftDefinition def, FactionHQ hq, GlobalPosition pos, Quaternion rot, float speed)
        {
            try
            {
                var spawner = NetworkSceneSingleton<Spawner>.i;
                if (spawner == null) return null;
                return spawner.SpawnAircraft(null, def.unitPrefab, null, 1f, default(LiveryKey), pos, rot, rot * Vector3.forward * speed,
                    null, hq, "npp-survey", 1f, 0.5f);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"survey: spawn of {def.unitName} failed: {ex.Message}");
                return null;
            }
        }

        private static void Despawn(Aircraft a)
        {
            try
            {
                var objects = NetworkManagerNuclearOption.i != null ? NetworkManagerNuclearOption.i.ServerObjectManager : null;
                if (objects != null && a.Identity != null) objects.Destroy(a.Identity, true);
                else Object.Destroy(a.gameObject);
            }
            catch { /* gone */ }
        }

        private static FactionHQ FirstHq()
        {
            try
            {
                foreach (var hq in FactionRegistry.GetAllHQs())
                    if (hq != null) return hq;
            }
            catch { /* no HQs yet */ }
            return null;
        }

        private static void WriteCsv(string path, List<AirframeProfile> rows)
        {
            var sb = new StringBuilder("name,key,measured,style,mass_kg,thrust_N,thrust_to_weight,wing_area_m2,wing_loading,corner_ms,max_speed_ms,g_limit,vectoring,guns,missile_range_m,sustained_turn_dps,peak_turn_dps,turn_bleed_ms2,accel_ms2,roll_dps,slow_pitch_dps,peak_g,notes\n");
            foreach (var p in rows)
            {
                sb.AppendLine(string.Join(",", new object[]
                {
                    Q(p.Name), Q(p.Key), p.Measured, p.Style, F(p.Mass), F(p.Thrust), F(p.ThrustToWeight, "0.000"), F(p.WingArea), F(p.WingLoading),
                    F(p.CornerSpeed), F(p.MaxSpeed), F(p.GLimit), p.Vectoring, p.Guns, F(p.MissileRange), F(p.SustainedTurn, "0.0"), F(p.PeakTurn, "0.0"),
                    F(p.TurnBleed, "0.0"), F(p.Accel, "0.0"), F(p.RollRate), F(p.SlowPitch), F(p.PeakG, "0.0"), Q(p.Notes),
                }));
            }
            File.WriteAllText(path, sb.ToString());
        }

        private static string Q(string s) => "\"" + (s ?? "").Replace("\"", "'") + "\"";
        private static string F(float v, string fmt = "0") => v.ToString(fmt, CultureInfo.InvariantCulture);

        /// <summary>Holds the game camera high above the map, far from every test jet.</summary>
        private sealed class ParkedCamera : CameraBaseState
        {
            public override void EnterState(CameraStateManager cam)
            {
                try
                {
                    cam.cameraPivot.SetParent(Datum.origin);
                    cam.transform.SetParent(cam.cameraPivot);
                    cam.transform.localPosition = Vector3.zero;
                }
                catch { /* camera only */ }
            }

            public override void LeaveState(CameraStateManager cam) { }

            public override void FixedUpdateState(CameraStateManager cam) { }

            public override void ChangeState(CameraStateManager cam) { }

            public override void UpdateState(CameraStateManager cam)
            {
                try
                {
                    cam.cameraPivot.localPosition = new GlobalPosition(16000f, 12000f, 16000f).AsVector3();
                    cam.transform.localPosition = Vector3.zero;
                    cam.transform.rotation = Quaternion.LookRotation(Vector3.down + Vector3.forward * 0.3f, Vector3.forward);
                }
                catch { /* camera only */ }
            }
        }
    }
}
