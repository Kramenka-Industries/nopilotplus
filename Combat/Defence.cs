using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Missile and gun defence for skilled AI pilots, flown through the mod's own rate controller instead of the
    /// stock evade's destination steering:
    /// - Notch: a radar missile still well out is beamed (the seeker's Doppler gain is weakest square to its line;
    ///   a SARH missile on its launcher's line) and dived into the ground clutter, pulling under the airframe's AoA
    ///   limit and easing off below corner speed so there is energy left for the break.
    /// - Break: the last-seconds hard turn with the lift vector rolled onto the missile's beam; a low-energy break
    ///   trades height for speed, and a break near the ground never pulls toward it.
    /// - Jink: gun defence against a fighter pointing at us from behind: hard reversals, or a diving extension when
    ///   we cannot win the turning fight (slow).
    /// - Terrain masking: when nothing is close enough to break for, fly low behind terrain that masks us from the
    ///   threat (steered through the AI's own destination/terrain following).
    /// - Countermeasures: flares against infrared missiles, jamming pods on incoming radar missiles.
    /// - Counter-missile shots: a missile spent on an incoming missile when the trade is worth it.
    /// Every action is gated on pilot skill (the mission editor slider, grown by Escalation): low-skill pilots leave
    /// missile defence to the stock AI. All runs hand the stick back cleanly, and a ground-rush pull-up (Controller)
    /// always wins.
    /// </summary>
    internal static class Defence
    {
        private enum Kind { Notch, Break, Jink }

        private const float AbortAltitude = 200f;   // m: lower than this, level defensive turns only
        private const float RecoverTime = 0.6f;     // s of wings-level recovery before handing back

        private sealed class Run
        {
            public Kind Kind;
            public int Phase;               // 0.. = manoeuvre, Recover = wings level, then hand back
            public float Start, PhaseStart;
            public Missile Missile;
            public Aircraft Attacker;
            public bool Extend;
            public Vector3 JinkUp;
            public float NextJink;
        }

        private sealed class Mask
        {
            public Unit Threat;
            public Vector3 Point;
            public float Since, NextSearch, Until;
            public bool IrThreat;
        }

        private const int Recover = 90;

        private static readonly Dictionary<Aircraft, Run> Runs = new Dictionary<Aircraft, Run>();
        private static readonly Dictionary<Aircraft, Mask> Masks = new Dictionary<Aircraft, Mask>();
        private static readonly Dictionary<Aircraft, float> NextCheck = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextMaskCheck = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextIntercept = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> GunThreatSince = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> LastDefence = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, Missile> LastDefended = new Dictionary<Aircraft, Missile>();
        private static readonly Dictionary<Aircraft, float> NextFlares = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, FlareEjector[]> EjectorCache = new Dictionary<Aircraft, FlareEjector[]>();
        private static readonly Dictionary<Aircraft, float> NextJam = new Dictionary<Aircraft, float>();
        private static readonly HashSet<Missile> Notched = new HashSet<Missile>();
        private static readonly HashSet<Missile> Intercepted = new HashSet<Missile>();

        internal static int Breaks, Notches, Jinks, MasksRun, Intercepts;

        internal static void Reset()
        {
            Runs.Clear();
            Masks.Clear();
            NextCheck.Clear();
            NextMaskCheck.Clear();
            NextIntercept.Clear();
            GunThreatSince.Clear();
            LastDefence.Clear();
            LastDefended.Clear();
            NextFlares.Clear();
            EjectorCache.Clear();
            NextJam.Clear();
            Notched.Clear();
            Intercepted.Clear();
        }

        internal static void Apply(Harmony harmony)
        {
            // Terrain masking steers through the AI's own terrain-following autopilot.
            Plugin.Patch("terrain masking steering",
                AccessTools.Method(typeof(AIPilotCombatModes), "RunEvadeMode"),
                postfix: nameof(RunEvadeModePostfix), owner: typeof(Defence));
        }

        private static void RunEvadeModePostfix(AIPilotCombatModes __instance, ref GlobalPosition evadeDestination)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (a == null || Survey.IsSubject(a) || !Masks.TryGetValue(a, out var st)) return;
                evadeDestination = new Vector3(st.Point.x, st.Point.y + Threat.CoverHeight, st.Point.z).ToGlobalPosition();
                Api.SteerTo(__instance, evadeDestination, Threat.CoverHeight);
            }
            catch { /* steering only */ }
        }

        internal static bool Flying(Aircraft a) => a != null && Runs.ContainsKey(a);
        internal static bool Masking(Aircraft a) => a != null && Masks.ContainsKey(a);

        /// <summary>The pull-up wins over any defence: called by Controller when a ground-rush pull-up starts.</summary>
        internal static void Abort(Aircraft a, string why)
        {
            if (a == null || !Runs.TryGetValue(a, out var run) || run.Phase >= Recover) return;
            Plugin.Log.LogInfo($"{Name(a)}: {run.Kind} broken off: {why}.");
            NextPhase(run, Recover);
        }

        /// <summary>Called every physics step from the FilterInputs postfix, before the controller's pull-up check.</summary>
        internal static void Tick(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.Defence.Value) return;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a) || Api.OnGround(a))
            {
                Runs.Remove(a);
                Masks.Remove(a);
                return;
            }
            try
            {
                float now = Time.time;
                if (Runs.TryGetValue(a, out var run))
                {
                    if (a.disabled) { Runs.Remove(a); return; }
                    Drive(a, run, now);
                    if (run.Phase >= Recover && now - run.PhaseStart > RecoverTime) Runs.Remove(a);
                    RunSupport(a, now);
                    return;
                }

                if (now >= CheckTime(a))
                {
                    NextCheck[a] = now + 0.25f;
                    if (TryStartDefence(a, now))
                    {
                        if (Runs.TryGetValue(a, out run)) Drive(a, run, now);
                        RunSupport(a, now);
                        return;
                    }
                    TickGunDefence(a, now);
                    if (Runs.TryGetValue(a, out run))
                    {
                        Drive(a, run, now);
                        RunSupport(a, now);
                        return;
                    }
                }
                MaskTick(a, now);
                if (Masks.TryGetValue(a, out var mask) && mask.IrThreat && Settings.HeatManagement.Value)
                {
                    // Running in on an infrared missile: low power keeps the engine cool while the terrain hides us.
                    var inputs = a.GetInputs();
                    if (inputs != null) inputs.throttle = Mathf.Min(inputs.throttle, 0.3f);
                }
                RunSupport(a, now);
            }
            catch (Exception ex)
            {
                Runs.Remove(a);
                Diagnostics.Warn("defence:" + a.GetInstanceID(), "Defence failed, handing back to the AI: " + ex);
            }
        }

        private static float CheckTime(Aircraft a)
        {
            if (!NextCheck.TryGetValue(a, out float t))
            {
                if (NextCheck.Count > 128) Api.Prune(NextCheck);
                t = 0f;
            }
            return t;
        }

        // ---- starting defences ----------------------------------------------------------------------

        private static bool TryStartDefence(Aircraft a, float now)
        {
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            float skill = Api.Skill(a);
            bool skilled = Api.Skilled(a);
            float reactionLate = skill <= 0.6f ? 0.5f : skill <= 0.9f ? 0.2f : 0f; // greener pilots see the missile later
            float breakEarly = profile?.BreakEarly ?? 0f;
            if (!Threat.Inbound(a, out var missile, out float dist, out float impact, out float closing)) return false;

            // Per-missile cooldown: another missile of a ripple is answered straight away; the same missile coming
            // back after an overshoot is answered again after 2.5 s.
            if (LastDefence.TryGetValue(a, out float last) && LastDefended.TryGetValue(a, out var lastM) && lastM == missile &&
                now - last < 2.5f) return false;

            bool radar = Threat.IsRadarGuided(missile);
            float alt = a.radarAlt;

            // Notch first when the radar missile is still well out and there is height to trade for clutter.
            if (skilled && Settings.Notch.Value && radar && impact > 2.2f + breakEarly - reactionLate && impact <= 10f &&
                alt > 600f && Notched.Add(missile))
            {
                Begin(a, Kind.Notch, missile, null, now, $"{Threat.SeekerType(missile)} missile {dist:0} m out, {impact:0.0} s: beaming it");
                Notches++;
                return true;
            }

            if (impact > 2.2f + breakEarly - reactionLate || impact < 0.4f) return false;
            // A slow-rolling jet breaks poorly: leave it to the stock evade unless it is skilled enough to judge.
            if (!skilled && profile != null && profile.RollRate < 90f) return false;

            LastDefence[a] = now;
            LastDefended[a] = missile;
            Begin(a, Kind.Break, missile, null, now, $"missile {dist:0} m out, {impact:0.0} s, {Vector3.Angle(a.transform.forward, missile.transform.position - a.transform.position):0} deg off the nose");
            Breaks++;
            return true;
        }

        private static void Begin(Aircraft a, Kind kind, Missile missile, Aircraft attacker, float now, string why)
        {
            // A defensive turn is flown by the stick now; masking's terrain following would only pull it low.
            Masks.Remove(a);
            var run = new Run
            {
                Kind = kind,
                Phase = 0,
                Start = now,
                PhaseStart = now,
                Missile = missile,
                Attacker = attacker,
            };
            Runs[a] = run;
            Plugin.Log.LogInfo($"{Name(a)}: {kind} ({why}).");
        }

        private static void NextPhase(Run run, int phase)
        {
            run.Phase = phase;
            run.PhaseStart = Time.time;
        }

        // ---- driving ---------------------------------------------------------------------------------

        private static void Drive(Aircraft a, Run run, float now)
        {
            float t = now - run.PhaseStart;
            Rigidbody rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
            Transform tr = rb.transform;
            Vector3 fwd = tr.forward, up = tr.up;
            Vector3 vel = Api.Velocity(a);
            float speed = vel.magnitude;
            float aoa = Api.AoA(a);
            float corner = Api.CornerSpeed(a);
            float pullLimit = (a.gForce > Settings.MaxPullG.Value || Stress.StressOf(a) > 0.75f) ? 0.25f : 1f;
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;

            // Low down only level defences; a ground-rush pull-up takes over above this anyway.
            if (run.Phase < Recover && a.radarAlt < AbortAltitude && !(run.Kind == Kind.Notch && a.radarAlt > 170f))
            {
                Plugin.Log.LogInfo($"{Name(a)}: {run.Kind} aborted below {AbortAltitude:0} m.");
                NextPhase(run, Recover);
            }

            Vector3 omega = Vector3.zero;
            float throttle = 1f;

            if (run.Phase >= Recover)
            {
                omega = Api.KeepUp(fwd, up, 2f);
                Controller.ApplyRates(a, omega, 1f, 1f);
                return;
            }

            switch (run.Kind)
            {
                case Kind.Notch:
                {
                    var m = run.Missile;
                    bool missileLive = m != null && !m.disabled;
                    Unit beamFrom = m;
                    if (missileLive && Threat.SeekerType(m) == "SARH" && m.owner != null && !m.owner.disabled) beamFrom = m.owner;
                    Vector3 threatDir = missileLive && beamFrom != null ? (beamFrom.transform.position - a.transform.position).normalized : -fwd;
                    Vector3 flatThreat = new Vector3(threatDir.x, 0f, threatDir.z);
                    if (flatThreat.sqrMagnitude < 1e-3f) flatThreat = Vector3.forward;
                    Vector3 beam = Vector3.Cross(Vector3.up, flatThreat.normalized);
                    if (Vector3.Dot(beam, fwd) < 0f) beam = -beam;
                    float sink = -vel.y;
                    float dive = a.radarAlt > 1500f ? 0.4f : a.radarAlt > 700f ? 0.22f : a.radarAlt > 350f ? 0.08f : -0.12f;
                    if (a.radarAlt < sink * 6f) dive = Mathf.Min(dive, -0.1f);
                    if (speed < corner * 1.1f && a.radarAlt > 1200f) dive += 0.15f;
                    Vector3 want = (beam + Vector3.down * dive).normalized;
                    Vector3 wantUp = want - fwd * Vector3.Dot(want, fwd);
                    Vector3 roll = wantUp.sqrMagnitude > 1e-3f ? Api.Turn(up, wantUp.normalized, 4f, 4f) : Vector3.zero;
                    roll = fwd * Vector3.Dot(roll, fwd);
                    float offBeam = Vector3.Angle(fwd, want);
                    bool aligned = wantUp.sqrMagnitude < 1e-3f || Vector3.Angle(up, wantUp) < 40f;
                    float cap = profile?.AlphaLimit ?? 20f;
                    float pull = Mathf.Min(offBeam * Mathf.Deg2Rad * 2f, 1.2f) * pullLimit;
                    pull *= Mathf.Clamp01((cap - aoa) / 4f);
                    pull *= Mathf.Lerp(0.3f, 1f, Mathf.InverseLerp(corner * 0.8f, corner * 0.95f, speed));
                    omega = offBeam < 8f ? Api.Turn(fwd, want, 2f, 0.6f) + Api.KeepUp(fwd, up, 1.5f)
                                         : roll + (aligned ? tr.right * -pull : Vector3.zero);
                    throttle = 1f;

                    float impactNow = 99f;
                    if (missileLive)
                    {
                        Vector3 rel = m.transform.position - a.transform.position;
                        Vector3 mv = m.rb != null ? m.rb.linearVelocity : Vector3.zero;
                        float closingNow = -Vector3.Dot(mv - vel, rel.normalized);
                        impactNow = closingNow > 1f ? rel.magnitude / closingNow : 99f;
                    }
                    if (!missileLive || t > 12f || a.radarAlt < 180f || impactNow < 2f)
                    {
                        Plugin.Log.LogInfo($"{Name(a)}: notch {(missileLive ? (impactNow < 2f ? "handing to the break" : "timed out") : "worked, missile gone")} after {t:0.0} s.");
                        if (missileLive && impactNow < 2f)
                        {
                            // Straight into the break on the same missile.
                            run.Kind = Kind.Break;
                            run.Missile = m;
                            Notched.Remove(m);
                        }
                        else
                        {
                            NextPhase(run, Recover);
                        }
                    }
                    break;
                }
                case Kind.Break:
                {
                    Vector3 threatDir = run.Missile != null && !run.Missile.disabled
                        ? (run.Missile.transform.position - a.transform.position).normalized
                        : -fwd;
                    Vector3 beam = fwd - threatDir * Vector3.Dot(fwd, threatDir);
                    if (beam.sqrMagnitude < 1e-3f) beam = Vector3.Cross(threatDir, Vector3.up);
                    beam.Normalize();
                    if (speed < 450f / 3.6f && a.radarAlt > 1500f) beam = (beam + Vector3.down * 0.6f).normalized;
                    if (a.radarAlt < 1000f && beam.y < 0f) { beam.y = 0.05f; beam.Normalize(); }
                    Vector3 wantUp = beam - fwd * Vector3.Dot(beam, fwd);
                    if (wantUp.sqrMagnitude < 1e-3f) wantUp = up;
                    Vector3 roll = Api.Turn(up, wantUp.normalized, 4f, 4f);
                    roll = fwd * Vector3.Dot(roll, fwd);
                    bool aligned = Vector3.Angle(up, wantUp) < 35f;
                    // AoA governor and energy floor: the pull eases off past the airframe's AoA limit and below
                    // corner speed, so a break at low speed turns the jet into a stall instead of a missile defeat.
                    float pullB = PullGovernor(a, aoa, speed, corner, profile, 2.6f * pullLimit);
                    omega = roll + (aligned ? tr.right * -pullB : Vector3.zero);
                    // Heat management: an infrared seeker sees engine thrust (TurbineEngine/JetNozzle IR intensity
                    // scales with power), so throttle back to idle against an IR missile: the engine cools and the
                    // flares outshine the jet. Keep power on against a radar missile and when very slow.
                    bool ir = run.Missile != null && !Threat.IsRadarGuided(run.Missile);
                    if (ir && Settings.HeatManagement.Value) throttle = speed < corner * 0.65f ? 0.7f : 0f;
                    if (t > 2.2f || (aligned && Vector3.Angle(fwd, beam) < 15f && t > 0.8f))
                    {
                        Plugin.Log.LogInfo($"{Name(a)}: break done after {t:0.0} s, {speed * 3.6f:0} km/h, {a.radarAlt:0} m.");
                        NextPhase(run, Recover);
                    }
                    break;
                }
                case Kind.Jink:
                {
                    var attacker = run.Attacker;
                    bool live = attacker != null && !attacker.disabled;
                    Vector3 rel = live ? attacker.transform.position - a.transform.position : -fwd * 1000f;
                    float dist = rel.magnitude;
                    Vector3 dir = rel / Mathf.Max(dist, 1f);
                    bool behind = Vector3.Angle(fwd, dir) > 90f;
                    bool aiming = live && Vector3.Angle(attacker.transform.forward, -dir) < 25f;
                    if (!live || !behind || dist > 3000f || (!aiming && t > 1f))
                    {
                        Plugin.Log.LogInfo($"{Name(a)}: jink done after {t:0.0} s{(live ? "" : ", attacker gone")}.");
                        NextPhase(run, Recover);
                        break;
                    }
                    if (run.Extend)
                    {
                        Vector3 away = -dir;
                        away.y = 0f;
                        if (away.sqrMagnitude < 0.01f) away = Api.FlatOf(fwd, fwd);
                        away.Normalize();
                        if (now >= run.NextJink)
                        {
                            run.JinkUp = Quaternion.AngleAxis(UnityEngine.Random.Range(-25f, 25f), Vector3.up) * away;
                            run.NextJink = now + 1.5f;
                        }
                        Vector3 course = run.JinkUp == Vector3.zero ? away : run.JinkUp;
                        float diveDeg = a.radarAlt > 2500f ? 25f : a.radarAlt > 1200f ? 10f : 0f;
                        Vector3 wanted = Quaternion.AngleAxis(diveDeg, Vector3.Cross(Vector3.up, course).normalized) * course;
                        omega = Api.Turn(fwd, wanted, 2.5f, 2f) + Api.KeepUp(fwd, up, 2f);
                        throttle = 1f;
                        if (t > 10f) { Plugin.Log.LogInfo($"{Name(a)}: extension done after {t:0.0} s, {speed * 3.6f:0} km/h."); NextPhase(run, Recover); }
                        break;
                    }
                    if (run.Phase == 0 && run.JinkUp == Vector3.zero)
                    {
                        Vector3 side = dir - fwd * Vector3.Dot(dir, fwd);
                        if (side.sqrMagnitude < 0.01f) side = tr.right * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
                        run.JinkUp = side.normalized;
                    }
                    if (run.Phase == 1 && now >= run.NextJink)
                    {
                        float turn = UnityEngine.Random.Range(90f, 150f) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
                        run.JinkUp = Quaternion.AngleAxis(turn, fwd) * (run.JinkUp == Vector3.zero ? up : run.JinkUp);
                        run.NextJink = now + UnityEngine.Random.Range(1.2f, 2.2f);
                    }
                    Vector3 wantUpJ = run.JinkUp - fwd * Vector3.Dot(run.JinkUp, fwd);
                    Vector3 rollJ = wantUpJ.sqrMagnitude > 1e-3f ? Api.Turn(up, wantUpJ.normalized, 5f, 5f) : Vector3.zero;
                    rollJ = fwd * Vector3.Dot(rollJ, fwd);
                    bool alignedJ = wantUpJ.sqrMagnitude < 1e-3f || Vector3.Angle(up, wantUpJ) < 40f;
                    float pullJ = PullGovernor(a, aoa, speed, corner, profile, 2.4f * pullLimit);
                    omega = rollJ + (alignedJ ? tr.right * -pullJ : Vector3.zero);
                    throttle = 1f;
                    if (t > 3f && run.Phase == 0)
                    {
                        run.Phase = 1;
                        run.NextJink = now + UnityEngine.Random.Range(0.8f, 1.5f);
                    }
                    if (t > 10f) { Plugin.Log.LogInfo($"{Name(a)}: jink timed out after {t:0.0} s."); NextPhase(run, Recover); }
                    break;
                }
                default:
                    NextPhase(run, Recover);
                    omega = Api.KeepUp(fwd, up, 2f);
                    break;
            }
            Controller.ApplyRates(a, omega, throttle, 1f);
        }

        /// <summary>
        /// Scales a requested nose-up pitch rate (rad/s): fades out past the airframe's AoA limit (the wing only
        /// mushes past it, and a departure-prone jet departs), and scales down below corner speed so a defensive turn
        /// keeps enough energy to finish. Vectoring jets are allowed more AoA.
        /// </summary>
        private static float PullGovernor(Aircraft a, float aoa, float speed, float corner, AirframeProfile profile, float requested)
        {
            float cap = profile != null ? Profiles.HuntAoACap(profile, false) : 24f;
            float aoaFactor = Mathf.Clamp01((cap - aoa) / 6f);
            float energyFactor = Mathf.Lerp(0.35f, 1f, Mathf.InverseLerp(corner * 0.7f, corner * 0.95f, speed));
            return requested * aoaFactor * energyFactor;
        }

        // ---- flares, jamming pods, counter-missile shots ---------------------------------------------

        private static void RunSupport(Aircraft a, float now)
        {
            if (!Threat.Inbound(a, out var missile, out float dist, out float impact, out _)) return;
            bool radar = Threat.IsRadarGuided(missile);
            if (radar)
            {
                if (!NextJam.TryGetValue(a, out float jamAt) || now >= jamAt)
                {
                    NextJam[a] = now + 0.2f;
                    JamPods(a, missile);
                }
            }
            else if (impact <= 5f && now >= NextFlare(a))
            {
                NextFlares[a] = now + 0.35f;
                try { a.countermeasureManager?.PopFlares(); } catch { /* no flares */ }
            }
            if (Api.Skilled(a) && Settings.CounterMissiles.Value) TryIntercept(a, now);
        }

        private static float NextFlare(Aircraft a) => NextFlares.TryGetValue(a, out float t) ? t : 0f;

        /// <summary>Jamming pods turned on an incoming radar missile (its seeker counts jamming aimed at it).</summary>
        private static void JamPods(Aircraft a, Missile m)
        {
            if (a?.weaponStations == null || m == null || m.disabled) return;
            try
            {
                for (int i = 0; i < a.weaponStations.Count; i++)
                {
                    var station = a.weaponStations[i];
                    if (station?.WeaponInfo == null || !station.WeaponInfo.jammer) continue;
                    var list = station.Weapons;
                    for (int j = 0; j < list.Count; j++)
                    {
                        if (list[j] is JammingPod pod)
                        {
                            pod.SetTarget(m);
                            pod.Fire(a, m, a.rb != null ? a.rb.linearVelocity : Vector3.zero, station, m.GlobalPosition());
                        }
                    }
                }
            }
            catch { /* pod gone */ }
        }

        /// <summary>
        /// Spend a missile on an incoming one when the trade is worth it. Threat (what the shot saves): 0.35,
        /// + 0.3 radar-guided (flares do nothing), + 0.15 slow, + 0.2 more than one inbound, + 0.2 out of flares,
        /// + 0.15 the launcher is ahead too, - 0.25 an infrared missile with flares in hand. Cost 0.6 / missiles left.
        /// Fires when threat - cost >= 0.35, the last missile only at threat >= 0.85, and (below the top skill band)
        /// only from 0.7 threat. Needs a weapon the game rates anti-missile, the missile within 35 deg of the nose
        /// and 3-12 s out.
        /// </summary>
        private static void TryIntercept(Aircraft a, float now)
        {
            if (NextIntercept.TryGetValue(a, out float next) && now < next) return;
            NextIntercept[a] = now + 0.5f;
            var mw = a.GetMissileWarningSystem();
            if (mw?.knownMissiles == null) return;
            var inbound = mw.knownMissiles;
            if (inbound.Count == 0) return;

            Missile best = null;
            float bestImpact = 0f;
            int count = 0;
            for (int i = 0; i < inbound.Count; i++)
            {
                var m = inbound[i];
                if (m == null || m.disabled) continue;
                count++;
                if (Intercepted.Contains(m)) continue;
                Vector3 rel = m.transform.position - a.transform.position;
                float dist = rel.magnitude;
                Vector3 mv = m.rb != null ? m.rb.linearVelocity : Vector3.zero;
                float closing = -Vector3.Dot(mv - a.rb.linearVelocity, rel / Mathf.Max(dist, 1f));
                if (closing < 50f) continue;
                float impact = dist / closing;
                if (impact < 3f || impact > 12f) continue;
                if (Vector3.Angle(a.transform.forward, rel) > 35f) continue;
                if (best == null || impact < bestImpact) { best = m; bestImpact = impact; }
            }
            if (best == null) return;

            float bestDist = Vector3.Distance(best.transform.position, a.transform.position);
            WeaponStation station = null;
            int missilesLeft = 0;
            if (a.weaponStations == null) return;
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo || !info.missile || info.bomb || s.Ammo <= 0) continue;
                if (info.effectiveness.antiAir >= 0.5f) missilesLeft += s.Ammo;
                if (info.effectiveness.antiMissile < 0.2f) continue;
                var req = info.targetRequirements;
                if (bestDist > req.maxRange * 0.8f || bestDist < Mathf.Max(req.minRange, 400f)) continue;
                if (station == null || info.effectiveness.antiMissile > station.WeaponInfo.effectiveness.antiMissile) station = s;
            }
            if (station == null) return;
            missilesLeft = Mathf.Max(missilesLeft, station.Ammo);

            string seeker = Threat.SeekerType(best);
            bool radarGuided = Threat.IsRadarGuided(best);
            float corner = Api.CornerSpeed(a);
            int flares = 0;
            try
            {
                if (!EjectorCache.TryGetValue(a, out var ejectors) || ejectors == null || ejectors.Length == 0)
                {
                    ejectors = a.GetComponentsInChildren<FlareEjector>(true);
                    EjectorCache[a] = ejectors;
                }
                for (int i = 0; i < ejectors.Length; i++) flares += ejectors[i] != null ? ejectors[i].ammo : 0;
            }
            catch { /* none */ }

            float threat = 0.35f;
            if (radarGuided) threat += 0.3f;
            if (a.speed < corner * 0.75f) threat += 0.15f;
            if (count > 1) threat += 0.2f;
            if (flares == 0) threat += 0.2f;
            if (!radarGuided && flares > 2) threat -= 0.25f;
            var launcher = best.owner;
            if (launcher != null && Vector3.Angle(a.transform.forward, launcher.transform.position - a.transform.position) < 30f) threat += 0.15f;
            float cost = 0.6f / Mathf.Max(1, missilesLeft);
            float skillGate = Api.Skill(a) >= 1.2f ? 0f : 0.7f;
            bool ok = threat - cost >= 0.35f && (missilesLeft > 1 || threat >= 0.85f) && threat >= skillGate;
            if (!ok) return;

            try
            {
                var wm = a.weaponManager;
                if (wm == null) return;
                wm.ClearTargetList();
                wm.AddTargetList(best);
                wm.SetActiveStation(station.Number);
                wm.Fire();
                Intercepted.Add(best);
                Intercepts++;
                NextIntercept[a] = now + 2f;
                Plugin.Log.LogInfo($"{Name(a)}: counter-missile shot, {station.WeaponInfo.weaponName} at a {seeker} missile {bestDist:0} m out " +
                                   $"({bestImpact:0.0} s); threat {threat:0.00} against cost {cost:0.00} ({missilesLeft} missiles).");
            }
            catch (Exception ex)
            {
                Intercepted.Add(best);
                Plugin.Log.LogWarning("Counter-missile shot failed: " + ex.Message);
            }
        }

        // ---- gun defence ----------------------------------------------------------------------------

        internal static void TickGunDefence(Aircraft a, float now)
        {
            if (!Api.Skilled(a) || !Settings.GunDefence.Value) { GunThreatSince.Remove(a); return; }
            if (Runs.TryGetValue(a, out var current) && current.Phase < Recover) return;
            if (Fight.Flying(a)) return;
            if (Threat.Inbound(a, out _, out _, out float impact, out _) && impact < 6f) { GunThreatSince.Remove(a); return; }
            Aircraft attacker = Threat.GunAttacker(a, 2500f, 15f);
            if (attacker == null) { GunThreatSince.Remove(a); return; }
            if (!GunThreatSince.TryGetValue(a, out float since)) { GunThreatSince[a] = now; return; }
            float react = Api.Skill(a) >= 1.2f ? 0.3f : 0.6f;
            if (now - since < react) return;
            float dist = Vector3.Distance(attacker.transform.position, a.transform.position);
            if (Fight.TryBait(a, attacker, dist, now))
            {
                GunThreatSince.Remove(a);
                return;
            }
            float corner = Api.CornerSpeed(a);
            // Slow and unable to turn with them: dive away and rebuild speed.
            bool extend = a.speed < corner * 0.8f && a.radarAlt > 1500f;
            Begin(a, Kind.Jink, null, attacker, now, $"{attacker.unitName} {dist:0} m behind with a gun solution; {(extend ? "extending away" : "breaking across")}");
            if (Runs.TryGetValue(a, out var run)) run.Extend = extend;
            Jinks++;
            GunThreatSince.Remove(a);
        }

        // ---- terrain masking ------------------------------------------------------------------------

        private static void MaskTick(Aircraft a, float now)
        {
            if (!Settings.TerrainMasking.Value || !Api.Skilled(a)) return;
            float next = NextMaskCheck.TryGetValue(a, out float t) ? t : 0f;
            if (now < next) return;
            // Stagger the checks across aircraft so the terrain line-of-sight searches do not all land in one step.
            NextMaskCheck[a] = now + 0.75f + (a.GetInstanceID() & 15) * 0.03125f;
            if (Runs.TryGetValue(a, out var run) && run.Phase < Recover) return;
            if (Fight.Flying(a)) return;

            Unit threat = FindMaskThreat(a);
            Masks.TryGetValue(a, out var st);
            if (threat == null)
            {
                if (st != null) EndMask(a, st, "threat gone");
                return;
            }
            if (st != null && (now > st.Until || (st.Threat != threat && now - st.Since > 3f)))
            {
                EndMask(a, st, now > st.Until ? "time" : "new threat");
                st = null;
            }
            if (st != null && now < st.NextSearch) return;
            Vector3 threatPos = threat.transform.position;
            Vector3 pos = a.transform.position;
            if (st != null && Threat.Blocked(threatPos, pos)) { st.NextSearch = now + 2f; return; }
            if (!Threat.TryFindCover(a, threatPos, out Vector3 point, out float coverDist))
            {
                if (st != null) EndMask(a, st, "no cover left");
                return;
            }
            if (st == null)
            {
                st = new Mask { Threat = threat, Since = now, Until = now + 25f };
                Masks[a] = st;
                MasksRun++;
                Plugin.Log.LogInfo($"{Name(a)}: terrain masking from {ThreatName(threat)}, cover {coverDist:0} m away at {point.y - Datum.LocalSeaY:0} m.");
            }
            st.Threat = threat;
            st.Point = point;
            st.NextSearch = now + 2f;
            st.IrThreat = threat is Missile mm && !Threat.IsRadarGuided(mm);
        }

        private static void EndMask(Aircraft a, Mask st, string why)
        {
            bool hidden = st.Threat != null && !st.Threat.disabled && Threat.Blocked(st.Threat.transform.position, a.transform.position);
            Plugin.Log.LogInfo($"{Name(a)}: terrain masking ended after {Time.time - st.Since:0.0} s ({why}){(hidden ? ", out of its sight" : "")}.");
            Masks.Remove(a);
        }

        /// <summary>A missile on its way (more than 3 s out), else a hostile behind inside 6 km pointing within 30 deg.</summary>
        private static Unit FindMaskThreat(Aircraft a)
        {
            if (a.radarAlt < 150f) return null;
            if (Threat.Inbound(a, out var m, out _, out float impact, out _) && impact > 3f) return m;
            return Threat.Pursuer(a, 6000f, 30f);
        }

        private static string ThreatName(Unit u)
        {
            if (u == null) return "unknown";
            if (u.definition != null && !string.IsNullOrEmpty(u.definition.unitName)) return u.definition.unitName;
            return u.name;
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
