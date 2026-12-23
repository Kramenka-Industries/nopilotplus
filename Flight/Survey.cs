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
    /// every installed fixed-wing airframe flies alone at 5 km in a clear test area far from the mission's units, in
    /// the jointed (complex) physics model (SetSimplePhysics is blocked and the LOD hooks held off; the mod's
    /// tactical hooks and the stock AI are off for it: Api.IsAi excludes the subject, its pilot step, pilot state
    /// changes and g damage are held), with the engines lit and spooled, through the tests under the mod's own rate
    /// controller:
    /// 1. accel: level at full throttle from the tested corner speed for 5 s;
    /// 2. turn: from corner speed, banked ~80 deg toward the FBW AoA limit for 8 s at full throttle, never above
    ///    the airframe's own g limit or the structure governor's safe g: sustained and peak turn rate, speed lost
    ///    per second, peak g, highest AoA (a departure aborts and retries the trial);
    /// 3. roll: full roll command for 3 s from 1.1x corner (capped at 0.98x top speed), bypassing the mod's
    ///    high-speed roll reduction: peak roll rate;
    /// 4. slow pitch: full pitch-up for 1.5 s at half corner speed: peak pitch rate (post-stall authority).
    /// Speed resets clear the velocity history so no g spike is read. A trial that loses, damages or departs the
    /// airframe, or has traffic come near, is retried (up to three attempts); only complete valid measurements are
    /// marked measured and saved. The survey aborts without touching the store if the mission ends or spawning
    /// fails repeatedly. The results are written to BepInEx/config/NoPilotPlus/airframe-profiles.json (a full survey
    /// refits the estimator and fleet thresholds when it has enough valid measurements; -nppOnly merges into the
    /// store and keeps the fleet-wide numbers) and to a CSV in the output folder. The game quits when done.
    /// </summary>
    internal static class Survey
    {
        private const int Attempts = 3;
        private const float TestAltitude = 5000f;
        private const float MinAircraftDistance = 15000f; // aircraft/missile this near abort the trial
        private const float MinGroundDistance = 7000f;

        private static Aircraft _subject;
        private static AirframeProfile _profile;
        private static Func<Aircraft, (Vector3 omega, float throttle)> _control;
        private static float _alpha = 25f, _prevAoa, _nextDiag, _rollRate = 5f;
        private static float _gLimit = 9f;          // fixed per-trial g cap at the tested corner speed
        private static float _corner = 180f;        // tested corner speed (m/s), for the turn test's throttle hold
        private static bool _verbose;
        private static bool _running;
        private static Action<string> _log;
        private static string _fail;
        private static string _lastSeen = "";
        private static string _hazardWhy;
        private static float _nextHazardCheck;
        private static int _initialParts;
        private static bool _trialActive;
        private static int _spawnCounter;
        private static bool _launched;

        internal static bool IsSubject(Aircraft a) => a != null && a == _subject;
        internal static bool Running => _running;

        /// <summary>
        /// Polled from Plugin.Update: starts the survey as soon as the request is seen, whether the switch was set
        /// before startup or ticked in Configuration Manager while the game is running (including mid-mission).
        /// </summary>
        internal static void Poll()
        {
            if (_launched || !Requested) return;
            _launched = true;
            Plugin.Instance.StartCoroutine(Launch());
        }

        /// <summary>Shows a message in the game's message feed (and logs it) so the survey state is visible in game.</summary>
        internal static void Notify(string message)
        {
            Log("survey: " + message);
            try
            {
                var ui = SceneSingleton<MessageUI>.i;
                if (ui != null) ui.GameMessage("No Pilot Plus: " + message);
            }
            catch (Exception ex) { Plugin.Log.LogWarning("survey: in-game message failed: " + ex.Message); }
        }

        /// <summary>
        /// The g the controller may pull during the current trial: fixed for the whole trial at the value computed
        /// at the tested corner speed (the airframe's own g limit and 0.85 of the measured structural break g at
        /// that speed). It deliberately does not fall as speed drops: a cap that shrinks with speed turns the turn
        /// test into a decaying transient instead of a steady maximum-rate turn.
        /// </summary>
        internal static float SafeG(Aircraft a) => _gLimit;

        /// <summary>
        /// Fixed g cap for a trial: the lower of the stock and fly-by-wire g limits and 85% of the measured
        /// structural break g at the tested corner speed (falling back to the g limit's own 1.5x estimate when the
        /// structure has not been measured yet).
        /// </summary>
        private static float ComputeTurnCap(Aircraft a, AirframeProfile p, float corner)
        {
            float lim = p != null && p.GLimit > 1f ? p.GLimit : 9f;
            if (p != null && p.FbwGLimit > 1f) lim = Mathf.Min(lim, p.FbwGLimit);
            float br = Stress.BreakAt(a, corner);
            if (br > 0f) lim = Mathf.Min(lim, br * 0.75f);
            else if (p != null) lim = Mathf.Min(lim, p.GLimit * 1.5f * 0.75f);
            return Mathf.Max(2f, lim);
        }

        /// <summary>Signed load factor: the acceleration measured along the cockpit's up axis (positive = pushing the pilot into the seat).</summary>
        private static float LoadG(Aircraft a)
        {
            try
            {
                var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                float g = Vector3.Dot(a.accel, rb.transform.up);
                return float.IsNaN(g) || float.IsInfinity(g) ? 0f : g;
            }
            catch { return 0f; }
        }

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
            // CheckRadarAlt (slow update) and SetLocalSim both switch a server AI aircraft to merged simple physics
            // out of the camera range or when it has no player owner; the test jet must stay in the jointed model.
            Plugin.Patch("survey: test jet never merges to simple physics",
                AccessTools.Method(typeof(Aircraft), nameof(Aircraft.SetSimplePhysics)),
                prefix: nameof(SimplePhysicsPrefix), owner: typeof(Survey));
            Plugin.Patch("survey: pilot step off",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.Pilot_OnAeroInputsApplied)),
                prefix: nameof(PilotStepPrefix), owner: typeof(Survey));
            Plugin.Patch("survey: test pilot g tolerance",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.TakeGForceDamage)),
                prefix: nameof(NoPilotDamagePrefix), owner: typeof(Survey));
            Plugin.Patch("survey: test pilot state held",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.SwitchState)),
                prefix: nameof(SwitchStatePrefix), owner: typeof(Survey));
            Plugin.Patch("survey: test pilot state held (new)",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.SwitchStateNew)),
                prefix: nameof(SwitchStatePrefix), owner: typeof(Survey));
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

        /// <summary>
        /// Blocks the switch to the merged single-body physics (called by SetLocalSim and CheckRadarAlt's distance
        /// check). If the jet was already merged when the subject was marked, it is split again here.
        /// </summary>
        private static bool SimplePhysicsPrefix(Aircraft __instance)
        {
            if (!IsSubject(__instance)) return true;
            try { if (__instance.simplePhysics) __instance.SetComplexPhysics(); }
            catch (Exception ex) { Plugin.Log.LogWarning("survey: could not keep the test jet jointed: " + ex.Message); }
            return false;
        }

        /// <summary>The test jet's pilot step is skipped: no AI state writing the controls, and no g damage from the speed resets.</summary>
        private static bool PilotStepPrefix(Pilot __instance)
        {
            if (__instance == null || !IsSubject(__instance.aircraft)) return true;
            __instance.velocityPrev = Vector3.zero; // "no previous sample": no g spike when the step resumes
            return false;
        }

        /// <summary>The test pilot takes no g damage: extreme readings during the speed resets must not kill or hurt it.</summary>
        private static bool NoPilotDamagePrefix(Pilot __instance) => __instance == null || !IsSubject(__instance.aircraft);

        /// <summary>No pilot state changes (landing, taxi, takeoff...) while the trial is flying: only the survey steers it.</summary>
        private static bool SwitchStatePrefix(Pilot __instance, PilotBaseState state) =>
            __instance == null || state == null || !IsSubject(__instance.aircraft) || !_trialActive;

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

        /// <summary>
        /// Clears [Survey] RunOnNextMission and verifies the file: a one-shot run must not fire again on the next
        /// mission even if BepInEx's Config.Save did not persist.
        /// </summary>
        private static void ClearConfigSwitch()
        {
            try
            {
                Settings.SurveyRun.Value = false;
                Plugin.Instance.Config.Save();
            }
            catch (Exception ex) { Log("survey: config save failed: " + ex.Message); }

            bool stillOn = Settings.SurveyRun != null && Settings.SurveyRun.Value;
            try
            {
                string path = Plugin.Instance.Config.ConfigFilePath;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string text = File.ReadAllText(path);
                    if (text.Contains("RunOnNextMission = true"))
                    {
                        File.WriteAllText(path, text.Replace("RunOnNextMission = true", "RunOnNextMission = false"));
                        Log("survey: cleared RunOnNextMission directly in the config file (Config.Save did not persist).");
                    }
                    stillOn = File.ReadAllText(path).Contains("RunOnNextMission = true");
                }
            }
            catch (Exception ex) { Log("survey: could not verify the config file: " + ex.Message); }
            if (stillOn) Log("survey: warning: [Survey] RunOnNextMission is still on disk; clear it before loading another mission.");
            else Log("survey: started from config [Survey] RunOnNextMission (switch cleared).");
        }

        /// <summary>Waits for a single-player mission, runs the survey and quits the game.</summary>
        internal static IEnumerator Launch()
        {
            // A survey turns the one-shot config switch off straight away (also on a command-line run) so it cannot
            // run twice, and verifies the file: Config.Save alone did not persist in the field once.
            if (Settings.SurveyRun != null && Settings.SurveyRun.Value) ClearConfigSwitch();
            else if (CommandLine) Log("survey: started from command line.");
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
            int waited = 0;
            while (!(GameManager.gameState == GameState.SinglePlayer && MissionManager.IsRunning))
            {
                yield return new WaitForSecondsRealtime(1f);
                if (++waited % 10 == 0)
                    Log($"survey: still waiting (game state {GameManager.gameState}, mission running {(MissionManager.IsRunning ? "yes" : "no")})");
            }
            Notify("flight-test survey active - starting measurements in 8 s");
            RecheckSwitchCleared();
            yield return new WaitForSecondsRealtime(8f);

            bool noQuit = Environment.GetCommandLineArgs().Any(a => a.Equals("-nppNoQuit", StringComparison.OrdinalIgnoreCase)) ||
                          (Settings.SurveyNoQuit != null && Settings.SurveyNoQuit.Value);
            yield return Run(outDir, only);
            RecheckSwitchCleared();
            try { File.WriteAllText(Path.Combine(outDir, "ALL-DONE.txt"), DateTime.Now.ToString("O")); } catch { /* best effort */ }
            yield return new WaitForSecondsRealtime(1f);
            if (!noQuit) Application.Quit();
        }

        /// <summary>
        /// Re-checks the one-shot switch after a run (Configuration Manager re-saves the config and can put the tick
        /// back): if it is on disk again it is cleared again so the next mission does not start another survey.
        /// </summary>
        private static void RecheckSwitchCleared()
        {
            try
            {
                if (Settings.SurveyRun != null && Settings.SurveyRun.Value)
                {
                    Settings.SurveyRun.Value = false;
                    Plugin.Instance.Config.Save();
                }
                string path = Plugin.Instance.Config.ConfigFilePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                string text = File.ReadAllText(path);
                if (!text.Contains("RunOnNextMission = true")) return;
                File.WriteAllText(path, text.Replace("RunOnNextMission = true", "RunOnNextMission = false"));
                Log("survey: cleared RunOnNextMission again (it was switched back on during the run).");
            }
            catch (Exception ex) { Log("survey: could not re-verify the config switch: " + ex.Message); }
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
            Notify($"flight-test survey running: {all.Count} airframe(s) to measure");
            _verbose = only.Length > 0;
            FactionHQ hq = FirstHq();
            if (hq == null)
            {
                Notify("survey stop: no faction HQ available");
                yield break;
            }
            var park = new ParkedCamera();
            _running = true;
            Plugin.Instance.StartCoroutine(ControlLoop());
            var results = new List<AirframeProfile>();
            bool aborted = false;
            int consecutiveSpawnFailures = 0;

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

                AirframeProfile result = null, lastProfile = null;
                string lastIssue = "not run";
                for (int attempt = 1; attempt <= Attempts && result == null; attempt++)
                {
                    if (!MissionActive)
                    {
                        Log("survey: mission ended; aborting the survey (store unchanged).");
                        aborted = true;
                        break;
                    }
                    Vector3 area = SafeSpawnPoint();
                    var pos = new GlobalPosition(
                        area.x + (attempt - 1) * 2500f + (i % 4) * 900f,
                        TestAltitude,
                        area.z - (attempt - 1) * 1800f + (i / 4 % 3) * 900f);
                    var rot = Quaternion.LookRotation(Vector3.forward, Vector3.up);
                    Aircraft a = Spawn(def, hq, pos, rot, 200f, out string spawnWhy);
                    if (a == null)
                    {
                        lastIssue = "spawn failed" + (string.IsNullOrEmpty(spawnWhy) ? "" : ": " + spawnWhy);
                        Log($"survey: {def.unitName}: attempt {attempt}: {lastIssue}");
                        consecutiveSpawnFailures++;
                        if (consecutiveSpawnFailures >= 3)
                        {
                            Log("survey: spawning failed three times in a row; aborting the survey (store unchanged).");
                            aborted = true;
                            break;
                        }
                        yield return null; // do not hammer the spawner within one frame
                        continue;
                    }
                    consecutiveSpawnFailures = 0;
                    _subject = a;
                    _profile = null;
                    _control = null;
                    _trialActive = false;
                    _fail = null;
                    _hazardWhy = null;
                    _nextHazardCheck = 0f;
                    _initialParts = 0;
                    ForceComplex(a);
                    yield return new WaitForSeconds(0.8f);
                    if (a == null || a.disabled)
                    {
                        lastIssue = "lost on spawn; " + _lastSeen;
                        _control = null;
                        Despawn(a);
                        _subject = null;
                        yield return null;
                        yield return new WaitForSeconds(0.3f);
                        continue;
                    }
                    ForceComplex(a);
                    _initialParts = a.partLookup != null ? a.partLookup.Count : 0;

                    var p = Profiles.ReadStatic(a);
                    lastProfile = p;
                    p.Attempts = attempt;
                    float corner = Mathf.Clamp(p.CornerSpeed, 60f, Mathf.Max(80f, p.MaxSpeed * 0.98f));
                    p.CornerTested = corner;
                    _profile = p;
                    _alpha = Mathf.Max(8f, p.AlphaLimit);
                    _prevAoa = 0f;
                    _corner = corner;
                    _gLimit = 9f; // fixed per trial in PhaseTurn, once the structure has been measured
                    _rollRate = Mathf.Clamp(p.FbwRollRate > 0.5f ? p.FbwRollRate : 5f, 1.5f, 10f);
                    if (_verbose)
                        Log($"  {p.Name} attempt {attempt}: corner {corner:0} (static {p.CornerSpeed:0}, max {p.MaxSpeed:0}) alpha {_alpha:0.0} roll {_rollRate:0.00} rad/s simple {a.simplePhysics}");

                    _control = Level;
                    _trialActive = true;
                    yield return Trial(a, p, corner);
                    _trialActive = false;

                    string why = _fail;
                    if (why == null && !Alive(a, out why)) { /* hazard check at trial end */ }
                    if (why == null)
                    {
                        p.Measured = true;
                        p.Issue = null;
                        result = p;
                    }
                    else
                    {
                        lastIssue = why;
                        p.Measured = false;
                        p.Issue = why;
                        Log($"survey: {p.Name}: attempt {attempt} failed: {why}");
                    }
                    _control = null;
                    Despawn(a);
                    _subject = null;
                    _profile = null;
                    yield return null;
                    yield return null;
                    yield return new WaitForSeconds(0.3f);
                }
                if (aborted) break;

                if (result != null)
                {
                    results.Add(result);
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "survey: {0,-28} T/W {1:0.00}  wingload {2,4:0}  corner {3,3:0}  turn {4,4:0.0} (peak {5,4:0.0}) deg/s  bleed {6,5:0.0}  accel {7,5:0.0}  roll {8,3:0}  slowpitch {9,3:0}  peak g {10,4:0.0}  vec {11}  alpha {12:0} (max {14:0})  fbw g {13:0.0}{15}",
                        result.Name, result.ThrustToWeight, result.WingLoading, result.CornerTested, result.SustainedTurn, result.PeakTurn, result.TurnBleed, result.Accel, result.RollRate, result.SlowPitch, result.PeakG,
                        result.Vectoring, result.AlphaLimit, result.FbwGLimit, result.MaxTurnAoA, (result.RelaxedStability ? "  relaxed" : "") + (result.Departs ? "  DEPARTS" : "")));
                }
                else
                {
                    var failed = lastProfile ?? new AirframeProfile { Name = def.unitName, Key = Profiles.Key(def) };
                    failed.Measured = false;
                    failed.Issue = lastIssue;
                    failed.Attempts = Attempts;
                    results.Add(failed);
                    Log($"survey: {failed.Name}: NOT MEASURED after {Attempts} attempts: {lastIssue}");
                }
            }

            _running = false;
            _subject = null;
            _control = null;
            _profile = null;
            _trialActive = false;
            if (aborted)
            {
                Notify("flight-test survey aborted (mission ended or spawn failed); store unchanged");
                yield break;
            }
            bool partial = only.Length > 0;
            Profiles.SaveSurvey(results, partial, Log);
            try { WriteCsv(Path.Combine(outDir, "airframe-survey.csv"), results); } catch (Exception ex) { Log("survey: csv: " + ex.Message); }
            int okCount = results.Count(r => r.Measured);
            Log($"survey: {okCount} measured, {results.Count - okCount} not measured.");
            Notify($"flight-test survey done: {okCount} measured, {results.Count - okCount} failed");
        }

        private static bool MissionActive =>
            GameManager.gameState == GameState.SinglePlayer && MissionManager.IsRunning;

        // ---- one trial ------------------------------------------------------------------------------

        private static IEnumerator Trial(Aircraft a, AirframeProfile p, float corner)
        {
            _control = Level;
            SetSpeed(a, corner);
            yield return new WaitForSeconds(0.3f);
            if (!Alive(a, out string why)) { _fail = why; yield break; }

            // Ignition first (a networked spawn lights the engines in OnStartServer; force the field if it did not),
            // then wait for the engines to spool up: turbines take seconds and report no thrust until they do.
            float t0 = Time.time;
            while (!a.Ignition && Time.time - t0 < 3f)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out why)) { _fail = why; yield break; }
            }
            if (!a.Ignition)
            {
                a.Ignition = true;
                Log($"  {p.Name}: ignition was off; set directly.");
            }
            // Engine components register themselves in Awake/OnEnable, which can lag the spawn by a few frames.
            float engineWait = Time.time;
            while (EngineCount(a) == 0 && Time.time - engineWait < 3f)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out why)) { _fail = why; yield break; }
            }
            if (!PowerPlantUsable(a, out string plantWhy)) { _fail = plantWhy; yield break; }

            float spoolStart = Time.time, lastSpoolLog = 0f;
            while (Time.time - spoolStart < 20f)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out why)) { _fail = why; yield break; }
                if (MinRpmRatio(a) >= 0.85f) break;
                if (_verbose && Time.time - lastSpoolLog > 2f)
                {
                    lastSpoolLog = Time.time;
                    Log(string.Format(CultureInfo.InvariantCulture, "  {p.Name} spool: rpm {0:P0} {1}", MinRpmRatio(a), Diag(a)));
                }
            }
            float spool = MinRpmRatio(a);
            if (spool < 0.85f)
            {
                _fail = string.Format(CultureInfo.InvariantCulture, "engines did not spool (RPM {0:P0})", spool);
                yield break;
            }
            yield return new WaitForSeconds(0.4f);
            if (!Alive(a, out why)) { _fail = why; yield break; }

            yield return PhaseAccel(a, p, corner);
            if (_fail != null) yield break;
            yield return PhaseTurn(a, p, corner);
            if (_fail != null) yield break;
            yield return PhaseRoll(a, p, corner);
            if (_fail != null) yield break;
            yield return PhaseSlowPitch(a, p, corner);
        }

        /// <summary>
        /// True when the aircraft has a power plant the tests can run on: any thrust or shaft-power capability and
        /// fuel. (TurbineEngine.GetThrust returns 0 by design; jets report thrust only after they have spooled.)
        /// </summary>
        private static bool PowerPlantUsable(Aircraft a, out string why)
        {
            why = null;
            int n = EngineCount(a);
            if (n == 0) { why = "no engines"; return false; }
            bool capable = false;
            try { if (a.GetMaxThrust(out float maxThrust) && maxThrust > 1f) capable = true; } catch { }
            if (!capable)
                try { if (a.GetMaxPower(out float maxPower) && maxPower > 1f) capable = true; } catch { }
            if (!capable)
                foreach (var e in AllEngines(a))
                {
                    if (e == null) continue;
                    try { if (e.GetMaxThrust() > 1f) capable = true; } catch { }
                    if (capable) break;
                }
            if (!capable) { why = "no engine thrust or power capability"; return false; }
            float fuel = 1f;
            try { fuel = a.GetFuelLevel(); } catch { }
            if (fuel <= 0.02f) { why = "no fuel"; return false; }
            return true;
        }

        /// <summary>
        /// Every engine on the aircraft: jets register in <c>engineStates</c> (Turbofan/Turbojet), propellers in
        /// <c>engines</c> (PropFan/ConstantSpeedProp); both lists are the aircraft's own and may overlap.
        /// </summary>
        private static IEnumerable<IEngine> AllEngines(Aircraft a)
        {
            if (a == null) yield break;
            if (a.engineStates != null)
                for (int i = 0; i < a.engineStates.Count; i++)
                    if (a.engineStates[i] != null) yield return a.engineStates[i];
            if (a.engines != null)
                for (int i = 0; i < a.engines.Count; i++)
                    if (a.engines[i] != null) yield return a.engines[i];
        }

        private static int EngineCount(Aircraft a)
        {
            int n = 0;
            if (a == null) return 0;
            if (a.engineStates != null) n += a.engineStates.Count;
            if (a.engines != null) n += a.engines.Count;
            return n;
        }

        /// <summary>Lowest RPM ratio across the engines (0-1); the survey waits for every engine to spool to 0.85.</summary>
        private static float MinRpmRatio(Aircraft a)
        {
            float min = 1f;
            int n = 0;
            foreach (var e in AllEngines(a))
            {
                n++;
                float r;
                try { r = e.GetRPMRatio(); } catch { r = 0f; }
                if (float.IsNaN(r) || float.IsInfinity(r)) r = 0f;
                min = Mathf.Min(min, r);
            }
            return n > 0 ? min : 0f;
        }

        private static IEnumerator PhaseAccel(Aircraft a, AirframeProfile p, float corner)
        {
            _control = Level;
            SetSpeed(a, corner);
            yield return new WaitForSeconds(0.6f);
            if (!Alive(a, out string why)) { _fail = why; yield break; }
            float v0 = a.rb.linearVelocity.magnitude;
            float alt0 = a.radarAlt;
            float t0 = Time.time;
            for (int s = 0; s < 5; s++)
            {
                if (_verbose && Alive(a, out _)) Log($"  {p.Name} accel t{s}: {Diag(a)}");
                yield return new WaitForSeconds(1f);
                if (!Alive(a, out why)) { _fail = why; yield break; }
                if (Mathf.Abs(a.radarAlt - alt0) > 350f) { _fail = "accel test not level"; yield break; }
            }
            float dt = Mathf.Max(0.5f, Time.time - t0);
            p.Accel = (a.rb.linearVelocity.magnitude - v0) / dt;
            if (float.IsNaN(p.Accel) || float.IsInfinity(p.Accel) || p.Accel < -6f || p.Accel > 25f)
                _fail = string.Format(CultureInfo.InvariantCulture, "implausible accel {0:0.0} m/s2", p.Accel);
        }

        private static IEnumerator PhaseTurn(Aircraft a, AirframeProfile p, float corner)
        {
            // One fixed g cap for the whole trial: the airframe's g limit or 75% of its measured structural break g
            // at the corner speed (whichever is lower). The cap does not shrink as speed changes, so the test measures
            // the steady turn the airframe can actually hold, not a decaying pull.
            _gLimit = ComputeTurnCap(a, p, corner);
            p.TurnCapG = _gLimit;
            Log(string.Format(CultureInfo.InvariantCulture,
                "  {0} turn cap {1:0.0} g at corner {2:0} m/s (limits {3:0.0} g / fbw {4:0.0} g, measured break {5:0.0} g)",
                p.Name, _gLimit, corner, p.GLimit, p.FbwGLimit, Stress.BreakAt(a, corner)));
            SetSpeed(a, corner);
            _control = MaxTurn;
            _prevAoa = 0f;
            float start = Time.time, startAlt = a.radarAlt, lastHeading = Heading(a);
            float peakRate = 0f, peakG = 0f, sumRate = 0f, maxAoa = 0f;
            float vStart = corner, vEnd = corner;
            bool sampling = false;
            float sampleStart = 0f;
            int samples = 0;
            _nextDiag = 0f;
            const float SettleTime = 6f; // the sustained turn is read from the last 3 s, once rate and speed have settled
            const float TotalTime = 9f;
            while (Time.time - start < TotalTime)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out string why)) { _fail = why; yield break; }
                float stress = Stress.StressOf(a);
                if (stress > 0.9f)
                {
                    _fail = string.Format(CultureInfo.InvariantCulture, "structure limit in the turn ({0:P0} joint load at {1:0.0} g)", stress, LoadG(a));
                    yield break;
                }
                float h = Heading(a);
                float dh = Mathf.Abs(Mathf.DeltaAngle(lastHeading, h));
                lastHeading = h;
                float rate = dh / Mathf.Max(1e-4f, Time.fixedDeltaTime);
                float aoa = Api.AoA(a);
                float speed = a.rb.linearVelocity.magnitude;
                maxAoa = Mathf.Max(maxAoa, aoa);
                if (Time.time - start > 1f)
                {
                    peakRate = Mathf.Max(peakRate, rate);
                    peakG = Mathf.Max(peakG, Mathf.Max(0f, LoadG(a)));
                }
                // Sustained samples come from the settled window at the end of the run: the entry roll-in and the
                // initial speed decay are over by then, and the throttle hold keeps the speed at the tested corner
                // speed where the airframe can hold it.
                if (Time.time - start > SettleTime)
                {
                    if (!sampling) { sampling = true; sampleStart = Time.time; vStart = speed; }
                    sumRate += rate;
                    samples++;
                    vEnd = speed;
                }
                if (maxAoa > _alpha + 15f)
                {
                    p.MaxTurnAoA = maxAoa;
                    p.Departs = true;
                    _fail = string.Format(CultureInfo.InvariantCulture, "departed in the turn (AoA {0:0} vs limit {1:0})", maxAoa, _alpha);
                    yield break;
                }
                if (a.radarAlt < startAlt - 1500f) { _fail = "turn test descended"; yield break; }
                if (_verbose && Time.time - start >= _nextDiag)
                {
                    _nextDiag = Time.time - start + 1f;
                    Log(string.Format(CultureInfo.InvariantCulture, "  {0} turn: spd {1:0} rate {2:0.0} g {3:0.0} cap {4:0.0} {5}", p.Name, speed, rate, LoadG(a), _gLimit, Diag(a)));
                }
            }
            p.SustainedTurn = samples > 0 ? sumRate / samples : 0f;
            p.PeakTurn = peakRate;
            float dt = Mathf.Max(0.1f, Time.time - sampleStart);
            p.TurnBleed = samples > 0 ? (vStart - vEnd) / dt : 0f;
            p.PeakG = peakG;
            p.MaxTurnAoA = maxAoa;
            p.Departs = maxAoa > _alpha + 15f;
            if (samples < 20 || p.SustainedTurn < 1f || p.PeakTurn < 1f)
                _fail = string.Format(CultureInfo.InvariantCulture,
                    "turn test gave no settled turn ({0} samples, end speed {1:0} m/s of {2:0})", samples, a.rb.linearVelocity.magnitude, corner);
        }

        private static IEnumerator PhaseRoll(Aircraft a, AirframeProfile p, float corner)
        {
            // Roll and pitch tests are not structure-limited turns: cap only by the airframe's own g limit.
            _gLimit = Mathf.Max(2f, Mathf.Min(p.GLimit > 1f ? p.GLimit : 9f, p.FbwGLimit > 1f ? p.FbwGLimit : 9f));
            float speed = Mathf.Clamp(corner * 1.1f, 60f, Mathf.Max(80f, p.MaxSpeed * 0.98f));
            _control = Level;
            SetSpeed(a, speed);
            yield return LevelOut(a, 4f);
            if (_fail != null) yield break;
            SetSpeed(a, speed);
            yield return new WaitForSeconds(0.2f);
            if (!Alive(a, out string why)) { _fail = why; yield break; }
            _control = Roll;
            float peak = 0f, tailSum = 0f;
            int tailN = 0;
            float start = Time.time;
            _nextDiag = 0f;
            while (Time.time - start < 3f)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out why)) { _fail = why; yield break; }
                var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                float rate = Mathf.Abs(rb.transform.InverseTransformDirection(rb.angularVelocity).z) * Mathf.Rad2Deg;
                if (Time.time - start > 0.35f) peak = Mathf.Max(peak, rate);
                if (Time.time - start > 1.8f) { tailSum += rate; tailN++; }
                if (_verbose && Time.time - start >= _nextDiag)
                {
                    _nextDiag = Time.time - start + 0.4f;
                    Log($"  {p.Name} roll: rate {rate:0} {Diag(a)}");
                }
            }
            p.RollRate = peak;
            float plateau = tailN > 0 ? tailSum / tailN : 0f;
            if (peak < 1f) _fail = "roll test produced no roll";
            else if (_verbose) Log($"  {p.Name} roll plateau {plateau:0} deg/s");
        }

        private static IEnumerator PhaseSlowPitch(Aircraft a, AirframeProfile p, float corner)
        {
            _gLimit = Mathf.Max(2f, Mathf.Min(p.GLimit > 1f ? p.GLimit : 9f, p.FbwGLimit > 1f ? p.FbwGLimit : 9f));
            float speed = Mathf.Max(50f, corner * 0.5f);
            _control = Level;
            SetSpeed(a, speed);
            yield return LevelOut(a, 4f);
            if (_fail != null) yield break;
            SetSpeed(a, speed);
            yield return new WaitForSeconds(0.2f);
            if (!Alive(a, out string why)) { _fail = why; yield break; }
            _control = PitchUp;
            float peak = 0f, startAlt = a.radarAlt, start = Time.time;
            while (Time.time - start < 1.5f)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out why)) { _fail = why; yield break; }
                var rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
                peak = Mathf.Max(peak, Mathf.Abs(rb.transform.InverseTransformDirection(rb.angularVelocity).x) * Mathf.Rad2Deg);
                // Post-stall authority is what this test measures: an airframe that pitches past its AoA limit (and
                // keeps pitching) is the interesting result, so only a runaway past 80 deg is a lost trial.
                if (Api.AoA(a) > Mathf.Max(80f, _alpha + 50f)) { _fail = "departed in slow pitch"; yield break; }
                if (a.radarAlt < startAlt - 1200f) { _fail = "slow pitch descended"; yield break; }
            }
            p.SlowPitch = peak;
            if (peak < 1f) _fail = "slow pitch produced no pitch";
        }

        /// <summary>Rolls wings level with the Level controller before a test (slow-rolling airframes need a few seconds).</summary>
        private static IEnumerator LevelOut(Aircraft a, float maxSeconds)
        {
            _control = Level;
            float start = Time.time;
            while (Time.time - start < maxSeconds)
            {
                yield return new WaitForFixedUpdate();
                if (!Alive(a, out string why)) { _fail = why; yield break; }
                if (Time.time - start < 0.25f) continue;
                var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
                if (Api.BankAngle(tr.forward, tr.up) < 8f && Mathf.Abs(a.rb.linearVelocity.y) < 15f) yield break;
            }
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
                    // Structure readings for the trial's own safe-g cap (Stress.SafeG uses the measured joints). Skip
                    // impossible spikes from the speed resets so the governor's break estimate stays real.
                    if (!a.simplePhysics && a.gForce < 30f) Stress.Measure(a);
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
            // then AoA error damped by AoA rate. A hard AoA guard backs the pull off at the limit so a clean test
            // airframe is never driven into a departure (Controller also caps the pitch rate by Survey.SafeG).
            Vector3 lv = tr.InverseTransformDirection(a.rb.linearVelocity);
            float aoa = Mathf.Atan2(-lv.y, Mathf.Max(lv.z, 1f)) * Mathf.Rad2Deg;
            float aoaRate = (aoa - _prevAoa) / Mathf.Max(1e-4f, Time.fixedDeltaTime);
            _prevAoa = aoa;
            float want = Mathf.Max(8f, _alpha - 1f);
            float speed = Mathf.Max(30f, a.rb.linearVelocity.magnitude);
            float ff = Mathf.Max(0f, LoadG(a)) * 9.81f / speed;
            float pull = ff + 0.08f * (want - aoa) - 0.03f * aoaRate;
            if (aoa > _alpha - 0.5f) pull = Mathf.Min(pull, Mathf.Max(0f, (want - aoa) * 0.15f));
            if (aoa > _alpha + 1.5f) pull = Mathf.Min(pull, -0.3f);
            pull = Mathf.Clamp(pull, -1f, 3f);
            // Hold the tested corner speed: full power below it, idle above it (the g cap is fixed for the whole
            // trial by Survey.SafeG, so the turn can be flown at a steady rate instead of decaying as speed rises).
            float throttle = speed < _corner ? 1f : 0f;
            return (roll + tr.right * -pull, throttle);
        }

        private static (Vector3, float) Roll(Aircraft a)
        {
            var tr = (a.CockpitRB() != null ? a.CockpitRB() : a.rb).transform;
            return (tr.forward * -_rollRate, 1f);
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
                float thrust = TotalThrust(a);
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

        private static float TotalThrust(Aircraft a)
        {
            float thrust = 0f;
            try
            {
                foreach (var e in AllEngines(a)) thrust += e.GetThrust();
            }
            catch { }
            return thrust;
        }

        private static void Remember(Aircraft a)
        {
            try
            {
                _lastSeen = $"pilot {(a != null && a.pilots != null && a.pilots.Length > 0 && a.pilots[0] != null && a.pilots[0].currentState != null ? a.pilots[0].currentState.GetType().Name : "none")}, " +
                            $"{(a != null ? a.radarAlt : 0f):0} m radar alt, {(a != null ? a.speed * 3.6f : 0f):0} km/h, g {(a != null ? a.gForce : 0f):0.0}";
            }
            catch { _lastSeen = "lost"; }
        }

        /// <summary>Alive, undamaged and in a clear test area. Throttled hazard scans (0.15 s) keep the fixed step cheap.</summary>
        private static bool Alive(Aircraft a, out string why)
        {
            why = null;
            if (a == null || a.disabled) { Remember(a); why = "lost (" + _lastSeen + ")"; return false; }
            if (Time.time >= _nextHazardCheck)
            {
                _nextHazardCheck = Time.time + 0.15f;
                _hazardWhy = DamageReason(a);
                if (_hazardWhy == null)
                {
                    string crowd = CrowdReason(a);
                    if (crowd != null) _hazardWhy = "traffic nearby: " + crowd;
                }
            }
            why = _hazardWhy;
            return why == null;
        }

        private static string DamageReason(Aircraft a)
        {
            try
            {
                if (a.unitState != Unit.UnitState.Active) return "unit state " + a.unitState;
                if (a.HasEjected()) return "pilot ejected";
                if (a.pilots != null)
                    for (int i = 0; i < a.pilots.Length; i++)
                    {
                        var pilot = a.pilots[i];
                        if (pilot != null && pilot.dead) return "pilot dead";
                    }
                if (a.damageables != null)
                    for (int i = 0; i < a.damageables.Count; i++)
                        if (a.damageables[i].Removed) return "part removed";
                if (a.partLookup != null)
                {
                    if (_initialParts > 0 && a.partLookup.Count < _initialParts) return "part lost";
                    for (int i = 0; i < a.partLookup.Count; i++)
                    {
                        var part = a.partLookup[i];
                        if (part == null || part.IsDetached()) return "part detached";
                    }
                }
            }
            catch { /* unreadable part list: treat as healthy until the next check */ }
            return null;
        }

        private static string CrowdReason(Aircraft a)
        {
            try
            {
                var all = UnitRegistry.allUnits;
                if (all == null) return null;
                Vector3 p = a.transform.position;
                for (int i = 0; i < all.Count; i++)
                {
                    var u = all[i];
                    if (u == null || ReferenceEquals(u, a) || u.disabled) continue;
                    float d = Vector3.Distance(u.transform.position, p);
                    float safe = u is Missile ? MinAircraftDistance * 1.2f : u is Aircraft ? MinAircraftDistance : MinGroundDistance;
                    if (d < safe) return $"{u.GetType().Name} {u.unitName} at {d:0} m";
                }
            }
            catch { /* unit registry changed under us */ }
            return null;
        }

        private static Vector3 SafeSpawnPoint()
        {
            Vector3 centroid = Vector3.zero;
            int n = 0;
            try
            {
                var all = UnitRegistry.allUnits;
                if (all != null)
                    for (int i = 0; i < all.Count; i++)
                    {
                        var u = all[i];
                        if (u == null || u.disabled) continue;
                        centroid += u.transform.position;
                        n++;
                    }
            }
            catch { }
            if (n > 0) centroid /= n;
            Vector3 best = centroid + new Vector3(0f, 0f, 45000f);
            float bestMin = -1f;
            float[] radii = { 30000f, 45000f, 60000f };
            for (int r = 0; r < radii.Length; r++)
                for (int k = 0; k < 16; k++)
                {
                    float ang = k * Mathf.PI * 2f / 16f;
                    Vector3 cand = centroid + new Vector3(Mathf.Cos(ang) * radii[r], 0f, Mathf.Sin(ang) * radii[r]);
                    float m = NearestUnitDistance(cand);
                    if (m > bestMin) { bestMin = m; best = cand; }
                }
            best.y = TestAltitude;
            if (bestMin < MinAircraftDistance)
                Log($"survey: warning: nearest unit is only {Mathf.Max(0f, bestMin):0} m from the best test area; trials there will retry.");
            return best;
        }

        private static float NearestUnitDistance(Vector3 p)
        {
            float min = float.MaxValue;
            try
            {
                var all = UnitRegistry.allUnits;
                if (all == null) return 100000f;
                for (int i = 0; i < all.Count; i++)
                {
                    var u = all[i];
                    if (u == null || u.disabled) continue;
                    float d = Vector3.Distance(u.transform.position, new Vector3(p.x, TestAltitude, p.z));
                    if (d < min) min = d;
                }
            }
            catch { }
            return min == float.MaxValue ? 100000f : min;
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
            // The reset is one instant velocity change: clear the previous-sample history so the next frame does not
            // compute a huge g-force from it (that spiked the structure governor's readings and, in simple physics,
            // fed a false g load into the airframe).
            a.velocityPrev = Vector3.zero;
            a.accel = Vector3.zero;
            a.gForce = 0f;
            if (a.pilots != null)
                for (int i = 0; i < a.pilots.Length; i++)
                {
                    var pilot = a.pilots[i];
                    if (pilot == null) continue;
                    pilot.velocityPrev = Vector3.zero;
                    pilot.accel = Vector3.zero;
                    pilot.gForce = 0f;
                }
        }

        private static void ForceComplex(Aircraft a)
        {
            try { if (a.simplePhysics) a.SetComplexPhysics(); }
            catch (Exception ex) { Plugin.Log.LogWarning("survey: could not split the test jet: " + ex.Message); }
        }

        private static Aircraft Spawn(AircraftDefinition def, FactionHQ hq, GlobalPosition pos, Quaternion rot, float speed, out string why)
        {
            why = null;
            try
            {
                var spawner = NetworkSceneSingleton<Spawner>.i;
                if (spawner == null) { why = "spawner missing"; return null; }
                // Every trial needs its own unit name: a duplicate name confuses the unit registry and the game.
                string name = "npp-survey-" + (++_spawnCounter);
                Aircraft a = spawner.SpawnAircraft(null, def.unitPrefab, null, 1f, default(LiveryKey), pos, rot, rot * Vector3.forward * speed,
                    null, hq, name, 1f, 0.5f);
                if (a == null) { why = "the spawner returned no aircraft"; return null; }
                return a;
            }
            catch (Exception ex)
            {
                why = ex.GetType().Name + ": " + ex.Message;
                Plugin.Log.LogWarning($"survey: spawn of {def.unitName} failed: {why}");
                return null;
            }
        }

        private static void Despawn(Aircraft a)
        {
            if (a == null) return;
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
            var sb = new StringBuilder("name,key,measured,style,mass_kg,thrust_N,thrust_to_weight,wing_area_m2,wing_loading,corner_ms,max_speed_ms,g_limit,vectoring,guns,missile_range_m,sustained_turn_dps,peak_turn_dps,turn_bleed_ms2,accel_ms2,roll_dps,slow_pitch_dps,peak_g,notes,status,attempts,corner_tested_ms,max_turn_aoa_deg,departs,turn_cap_g\n");
            foreach (var p in rows)
            {
                sb.AppendLine(string.Join(",", new object[]
                {
                    Q(p.Name), Q(p.Key), p.Measured, p.Style, F(p.Mass), F(p.Thrust), F(p.ThrustToWeight, "0.000"), F(p.WingArea), F(p.WingLoading),
                    F(p.CornerSpeed), F(p.MaxSpeed), F(p.GLimit), p.Vectoring, p.Guns, F(p.MissileRange), F(p.SustainedTurn, "0.0"), F(p.PeakTurn, "0.0"),
                    F(p.TurnBleed, "0.0"), F(p.Accel, "0.0"), F(p.RollRate), F(p.SlowPitch), F(p.PeakG, "0.0"), Q(p.Notes),
                    Q(p.Measured ? "ok" : (p.Issue ?? "not measured")), p.Attempts, F(p.CornerTested, "0"), F(p.MaxTurnAoA, "0.0"), p.Departs, F(p.TurnCapG, "0.0"),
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
