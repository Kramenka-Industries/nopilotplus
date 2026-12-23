using System;
using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Air-to-air fighting for skilled AI pilots, flown through the mod's own rate controller (full stick authority,
    /// so the safe-g, AoA and energy limits are the controller's and each manoeuvre's governors):
    /// - Hunt: pursue a hostile aircraft (lead pursuit, lag when overshooting, high/low yo-yo, one- or two-circle
    ///   merge), pull with the airframe's rate scale, energy floor and AoA cap, fire guns and snap missiles inside
    ///   range; when the target gets behind and the airframe or the energy picture says so, extend and come back;
    ///   recover and hand back otherwise.
    /// - Crank: for airframes that lose jousts, turn off the bandit's nose (shooting first while cranking), drag
    ///   (tail on, full power, a little lower) once inside the bandit's missile reach, then pump back in.
    /// - Bait: lead a pursuer at a ridge when low with a turn-fighter that can out-pull them.
    /// - Cobra (defensive): against a fighter closing on the tail, idle to bleed and snap the nose up past 90 deg
    ///   so it overshoots, then pursue; Kulbit (offensive): point the nose on a target off the nose for a shot.
    ///   Both only for airframes that suit them, never departure-prone jets, above 1 km, and the stock AI's
    ///   ejection check is held off during them.
    /// Only server AI pilots in the fixed-wing combat state are affected; low-skill pilots leave the stock AI alone.
    /// </summary>
    internal static class Fight
    {
        private enum Kind { Hunt, Crank, Bait, Cobra, Kulbit }

        private const int Recover = 100;
        private const float CheckInterval = 0.25f;
        private const float BlendOut = 0.4f;
        private const float MaxRecovery = 8f;
        private const float MinGap = 3f;
        private const float HuntRange = 4000f, HuntDropRange = 4800f, HuntMaxSeconds = 20f;
        private const float CobraEntry = 520f / 3.6f;
        private const float BleedLimit = 6f;

        private sealed class Run
        {
            public Kind Kind;
            public int Phase;              // 0.. manoeuvre phases, Recover = recovery, then blend-out
            public float Start, PhaseStart;
            public Aircraft Target;
            public float BlendStart = -1f;
            public float Side;             // crank: +1 / -1 turn side; yaw-roll bell uses it too
            public float BestAim = 180f;
            public Vector3 RidgeFace;      // bait: where the rising ground reaches our height (local)
            public float RidgeCrest;       // bait: the ridge top (local y)
            public float BaitMargin;       // bait: safety factor on the pull-up distance
            public string YoyoLogged;
            public bool PincerLogged;
            public bool MergeChosen;
            public float OneCircleUntil;
            public float StartedMissiles, StartedAmmo;
        }

        private static readonly Dictionary<Aircraft, Run> Runs = new Dictionary<Aircraft, Run>();
        private static readonly Dictionary<Aircraft, float> NextCheck = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> LastEnd = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<(Aircraft, Kind), float> Cooldown = new Dictionary<(Aircraft, Kind), float>();

        internal static int Hunts, Cranks, Baits, Cobras, Kulbits;

        internal static void Reset()
        {
            Runs.Clear();
            NextCheck.Clear();
            LastEnd.Clear();
            Cooldown.Clear();
        }

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            // A post-stall manoeuvre points the nose past 90 deg AoA on purpose: the stock ejection check must not bail out.
            Plugin.Patch("fight: no ejecting mid-manoeuvre",
                HarmonyLib.AccessTools.Method(typeof(AIPilotCombatModes), "EjectionCheck"),
                prefix: nameof(EjectionCheckPrefix), owner: typeof(Fight));
        }

        private static bool EjectionCheckPrefix(AIPilotCombatModes __instance)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (a == null || !Settings.Enabled.Value || !PostStalling(a)) return true;
                if (a.partDamageTracker != null && a.partDamageTracker.GetDetachedRatio() > 0.12f) return true;
                return a.radarAlt < 40f; // near the ground the stock checks stand
            }
            catch { return true; }
        }

        internal static bool Flying(Aircraft a) => a != null && Runs.ContainsKey(a);

        /// <summary>True while this aircraft is hunting (or has split to fight) the given target.</summary>
        internal static bool IsTargeting(Aircraft a, Aircraft target)
        {
            if (a == null || target == null) return false;
            if (Runs.TryGetValue(a, out var r) && r.Target == target) return true;
            return false;
        }

        /// <summary>True while the hunt is in its pursuit phase and does its own shooting.</summary>
        internal static bool IsPursuing(Aircraft a) => a != null && Runs.TryGetValue(a, out var r) && r.Kind == Kind.Hunt && r.Phase == 0;

        /// <summary>True during a post-stall manoeuvre (the stock ejection check is held off then).</summary>
        internal static bool PostStalling(Aircraft a) => a != null && Runs.TryGetValue(a, out var r) && (r.Kind == Kind.Cobra || r.Kind == Kind.Kulbit) && r.Phase < Recover;

        internal static string Describe(Aircraft a)
        {
            if (a == null || !Runs.TryGetValue(a, out var r)) return "a turn";
            return r.Phase >= Recover ? $"{r.Kind} recovery" : r.Kind.ToString();
        }

        private static bool Ready(Aircraft a, Kind kind, float gap, float now)
        {
            var key = (a, kind);
            if (Cooldown.TryGetValue(key, out float until) && now < until) return false;
            if (Cooldown.Count > 256) Cooldown.Clear();
            Cooldown[key] = now + gap;
            return true;
        }

        // ---- hook ------------------------------------------------------------------------------------

        internal static void Tick(Aircraft a)
        {
            if (a == null) return;
            if (!Settings.Enabled.Value || !Settings.Fight.Value) return;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a) || Api.OnGround(a))
            {
                Runs.Remove(a);
                return;
            }
            try
            {
                float now = Time.time;
                Shots.Riposte(a);
                if (Runs.TryGetValue(a, out var run))
                {
                    if (a.disabled || Retreat.IsRetreating(a)) { Runs.Remove(a); return; }
                    if (Defence.Flying(a)) return; // a missile or gun defence has the stick this step; the fight resumes after
                    Drive(a, run, now);
                    return;
                }
                if (!Api.Skilled(a) || Defence.Flying(a) || Retreat.IsRetreating(a)) return;
                if (NextCheck.TryGetValue(a, out float next) && now < next) return;
                NextCheck[a] = now + CheckInterval;
                if (TryPostStall(a, now) || TryCrank(a, now) || TryHunt(a, now))
                    if (Runs.TryGetValue(a, out run)) Drive(a, run, now);
            }
            catch (Exception ex)
            {
                Runs.Remove(a);
                Diagnostics.Warn("fight:" + a.GetInstanceID(), "Fight control failed, handing back to the AI: " + ex);
            }
        }

        // ---- starting --------------------------------------------------------------------------------

        private static bool TryHunt(Aircraft a, float now)
        {
            if (a.radarAlt < 500f) return false;
            float corner = Api.CornerSpeed(a);
            if (a.speed < Mathf.Max(60f, corner * 0.45f)) return false;
            if (LastEnd.TryGetValue(a, out float end) && now - end < MinGap) return false;

            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            Unit ct = Api.CombatTarget(Api.CombatState(a));
            Aircraft target = ct as Aircraft;
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            if (profile != null && profile.Style == "striker" && target == null) return false; // a bomber does not go dogfighting
            // A wingman that has split off goes after its own target first (cover, or a support aircraft).
            if (Wingmen.TryGetTarget(a, out var splitTarget) && !splitTarget.disabled)
            {
                float sd = Vector3.Distance(splitTarget.transform.position, pos);
                if (sd < HuntDropRange * 2f)
                {
                    Begin(a, Kind.Hunt, 0, splitTarget, now, $"split target {Name(splitTarget)} {sd:0} m away");
                    Hunts++;
                    return true;
                }
            }
            float dist = 0f, offNose = 180f;
            if (target != null && !target.disabled)
            {
                Vector3 rel = target.transform.position - pos;
                dist = rel.magnitude;
                offNose = Vector3.Angle(fwd, rel);
                if (dist > HuntDropRange || offNose > 110f) target = null;
            }
            // The stock target is not an aircraft (a ground task, or none): only a hostile that is an immediate threat —
            // pointing at us inside 6 km, or close behind inside 2.5 km — is fought, never a bandit merely ahead.
            if (target == null) target = Threat.ImmediateThreat(a, 6000f, 2500f, out dist, out offNose);
            if (target == null) return false;

            Begin(a, Kind.Hunt, 0, target, now, $"target {dist:0} m, {offNose:0} deg off the nose");
            Hunts++;
            return true;
        }

        private static bool TryCrank(Aircraft a, float now)
        {
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            if (profile == null || !profile.JoustAverse) return false;
            // Crank is for air-to-air engagements: not for a ground task the commander (or the stock AI) gave us.
            if (Interop.IsTasked(a) && !(Api.CombatTarget(Api.CombatState(a)) is Aircraft)) return false;
            if (!Ready(a, Kind.Crank, 20f, now)) return false;
            if (a.radarAlt < 700f) return false;
            Aircraft target = Threat.NearestHostile(a, 16000f, 40f, out float dist, out _);
            if (target == null || dist < 4500f) return false;
            float aspect = Vector3.Angle(target.transform.forward, a.transform.position - target.transform.position);
            if (aspect > 35f) return false; // not coming at us
            Begin(a, Kind.Crank, 0, target, now, $"bandit {dist:0} m, {aspect:0} deg off its nose: cranking instead of jousting ({profile.Style})");
            var run = Runs[a];
            Vector3 rel = target.transform.position - a.transform.position;
            run.Side = Vector3.Dot(Vector3.Cross(Vector3.up, a.transform.forward), rel) > 0f ? -1f : 1f; // away from the side it is on
            Cranks++;
            return true;
        }

        private static bool TryPostStall(Aircraft a, float now)
        {
            if (!Settings.PostStall.Value || Api.Skill(a) < Settings.PostStallMinSkill.Value) return false;
            if (a.radarAlt < 1000f) return false;
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            if (profile != null && (!profile.PostStallSuits || profile.Departs || (profile.RelaxedStability && !profile.Measured))) return false;

            // Defensive Cobra: a fighter closing on the tail to gun or ram.
            Aircraft tail = Threat.NearestBehind(a, 1500f, out float tdist, out _);
            if (tail != null && Ready(a, Kind.Cobra, 25f, now))
            {
                Vector3 rel = tail.transform.position - a.transform.position;
                Vector3 tv = tail.rb != null ? tail.rb.linearVelocity : Vector3.zero;
                float closing = -Vector3.Dot(tv - Api.Velocity(a), rel / Mathf.Max(tdist, 1f));
                bool aiming = Vector3.Angle(tail.transform.forward, -rel) < 30f;
                if (aiming && closing > 40f && a.speed > 300f / 3.6f && a.speed < 560f / 3.6f)
                {
                    Begin(a, Kind.Cobra, 0, tail, now, $"{Name(tail)} {tdist:0} m on the tail, closing {closing:0} m/s: Cobra");
                    Cobras++;
                    return true;
                }
            }

            // Offensive Kulbit: an air-to-air target well off the nose but in missile reach (never against a ground task).
            Aircraft target = Api.CombatTarget(Api.CombatState(a)) as Aircraft;
            if (target != null && !target.disabled && a.radarAlt > 2500f && Ready(a, Kind.Kulbit, 25f, now))
            {
                Vector3 rel = target.transform.position - a.transform.position;
                float d = rel.magnitude;
                float off = Vector3.Angle(a.transform.forward, rel);
                if (d < 3000f && off >= 40f && off <= 90f && Shots.AamStation(a, d, 0.85f, 3500f, out _) != null)
                {
                    Begin(a, Kind.Kulbit, 0, target, now, $"Kulbit: target {d:0} m, {off:0} deg off the nose");
                    Kulbits++;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Ridge bait, called from the gun defence when a pursuer is close behind and low.</summary>
        internal static bool TryBait(Aircraft a, Aircraft attacker, float dist, float now)
        {
            if (!Settings.Fight.Value || !Settings.PostStall.Value || Api.Skill(a) < Settings.PostStallMinSkill.Value) return false;
            if (a.radarAlt > 450f || !Ready(a, Kind.Bait, 30f, now)) return false;
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            float turn = profile?.SustainedTurn ?? 14f;
            if (profile != null && profile.Style != "turn" && profile.GLimit < 8f) return false;
            if (!Threat.TryFindRidge(a, out float face, out float crest)) return false;
            Vector3 dir = Api.Velocity(a);
            dir.y = 0f;
            if (dir.sqrMagnitude < 1f) return false;
            dir.Normalize();
            Begin(a, Kind.Bait, 0, attacker, now, $"{Name(attacker)} {dist:0} m behind, ridge {face:0} m ahead, {crest - a.transform.position.y:0} m above us");
            var run = Runs[a];
            run.RidgeFace = a.transform.position + dir * face;
            run.RidgeCrest = crest;
            run.BaitMargin = 1.25f;
            Baits++;
            return true;
        }

        private static void Begin(Aircraft a, Kind kind, int phase, Aircraft target, float now, string why)
        {
            if (Runs.Count > 64) Api.Prune(Runs);
            Cooldown[(a, kind)] = now + Mathf.Max(CooldownGap(kind), 1f);
            var run = new Run
            {
                Kind = kind,
                Phase = phase,
                Start = now,
                PhaseStart = now,
                Target = target,
                StartedMissiles = MissilesLeft(a),
                StartedAmmo = AmmoLeft(a),
            };
            Runs[a] = run;
            Plugin.Log.LogInfo($"{Name(a)}: {kind} ({why}).");
        }

        private static float CooldownGap(Kind kind) => kind == Kind.Crank ? 20f : kind == Kind.Bait ? 30f : kind == Kind.Cobra ? 25f : kind == Kind.Kulbit ? 25f : 0f;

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
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            float pullLimit = (a.gForce > Settings.MaxPullG.Value || Stress.StressOf(a) > 0.75f) ? 0.25f : 1f;

            bool haveTarget = run.Target != null && !run.Target.disabled;
            float targetDist = haveTarget ? Vector3.Distance(run.Target.transform.position, a.transform.position) : 0f;
            Vector3 lookDir = haveTarget
                ? Lead(run.Target, a.transform.position, Mathf.Clamp(targetDist / 900f, 0.2f, 1.2f))
                : Api.FlatOf(fwd, fwd);
            float offNose = Vector3.Angle(fwd, lookDir);
            float aoaCap = Profiles.HuntAoACap(profile, targetDist < 1200f && offNose < 30f);

            float abortFloor = run.Kind == Kind.Bait ? (run.Phase == 1 ? 0f : 40f)
                : run.Kind == Kind.Cobra || run.Kind == Kind.Kulbit ? 900f : 500f;
            if (run.Phase < Recover && a.radarAlt < abortFloor)
            {
                Plugin.Log.LogInfo($"{Name(a)}: {run.Kind} aborted below {abortFloor:0} m.");
                NextPhase(run, Recover);
            }

            Vector3 omega = Vector3.zero;
            float throttle = 1f;
            bool postStall = false;

            if (run.Phase >= Recover)
            {
                // Recovery: wings level, nose slightly low for speed, heading for the target if it is close.
                float pitchDeg = a.radarAlt < 1200f ? 10f : -8f;
                Vector3 flat = haveTarget && targetDist < 8000f ? Api.FlatOf(lookDir, fwd) : Api.FlatOf(vel.sqrMagnitude > 2500f ? vel : fwd, fwd);
                Vector3 wanted = Quaternion.AngleAxis(-pitchDeg, Vector3.Cross(Vector3.up, flat).normalized) * flat;
                omega = Api.Turn(fwd, wanted, 1.5f, 1.5f) + Api.KeepUp(fwd, up, 2f);
                throttle = 1f;
                bool recovered = speed >= 250f / 3.6f && Mathf.Abs(aoa) < 15f && t > 1f;
                if ((recovered || t > MaxRecovery) && run.BlendStart < 0f) run.BlendStart = now;
            }
            else
            {
                switch (run.Kind)
                {
                    case Kind.Hunt:
                        omega = DriveHunt(a, run, tr, fwd, up, vel, speed, aoa, corner, profile, pullLimit, aoaCap, haveTarget, targetDist, lookDir, offNose, t, now, ref throttle);
                        break;
                    case Kind.Crank:
                        omega = DriveCrank(a, run, tr, fwd, up, vel, speed, aoa, corner, profile, pullLimit, haveTarget, targetDist, lookDir, offNose, t, now, ref throttle);
                        break;
                    case Kind.Bait:
                        omega = DriveBait(a, run, tr, fwd, up, vel, speed, pullLimit, t, ref throttle);
                        break;
                    case Kind.Cobra:
                        omega = DriveCobra(a, run, tr, fwd, up, vel, speed, aoa, corner, profile, pullLimit, haveTarget, targetDist, lookDir, offNose, t, ref throttle, ref postStall);
                        break;
                    case Kind.Kulbit:
                        omega = DriveKulbit(a, run, fwd, up, lookDir, offNose, t, ref postStall);
                        break;
                }
            }

            // Handing back: fade from our commands to what the AI and its filters asked for.
            float k = 1f;
            if (run.BlendStart >= 0f)
            {
                k = 1f - Mathf.Clamp01((now - run.BlendStart) / BlendOut);
                if (k <= 0f)
                {
                    Runs.Remove(a);
                    LastEnd[a] = now;
                    int missiles = Mathf.RoundToInt(Mathf.Max(0f, run.StartedMissiles - MissilesLeft(a)));
                    int rounds = Mathf.Max(0, Mathf.RoundToInt(run.StartedAmmo - AmmoLeft(a)) - missiles);
                    Plugin.Log.LogInfo($"{Name(a)}: {run.Kind} done in {now - run.Start:0.0} s, {speed * 3.6f:0} km/h; " +
                                       $"fired {missiles} missile(s), {rounds} round(s){(run.BestAim < 180f ? $", best aim {run.BestAim:0.0} deg" : "")}; back to the AI.");
                    return;
                }
            }
            Controller.ApplyRates(a, omega, throttle, k, postStall: postStall);
        }

        // ---- hunt ------------------------------------------------------------------------------------

        private static Vector3 DriveHunt(Aircraft a, Run run, Transform tr, Vector3 fwd, Vector3 up, Vector3 vel, float speed, float aoa,
            float corner, AirframeProfile profile, float pullLimit, float aoaCap, bool haveTarget, float targetDist, Vector3 lookDir, float offNose,
            float t, float now, ref float throttle)
        {
            if (run.Phase == 1)
            {
                // Extend: run out level-ish at full power, a slight climb, until fast and clear; shoot back over the shoulder.
                Vector3 outbound = (Api.FlatOf(vel, fwd) + Vector3.up * 0.09f).normalized;
                Vector3 outOm = Api.Turn(fwd, outbound, 1.5f, 1.2f) + Api.KeepUp(fwd, up, 2f);
                if (haveTarget) Shots.Parthian(a, run.Target);
                if (targetDist > 3000f && speed > corner * 1.15f && t > 3f || t > 10f || !haveTarget) NextPhase(run, 2);
                return outOm;
            }
            if (run.Phase == 2)
            {
                // Come back round onto the target at a sustainable rate, then hunt again.
                Vector3 wantUp = lookDir - fwd * Vector3.Dot(lookDir, fwd);
                Vector3 rollW = wantUp.sqrMagnitude > 1e-4f ? Api.Turn(up, wantUp.normalized, 4f, 3f) : Vector3.zero;
                rollW = fwd * Vector3.Dot(rollW, fwd);
                bool rolled = wantUp.sqrMagnitude < 1e-4f || Vector3.Angle(up, wantUp) < 60f;
                Vector3 backOm = rollW + (rolled ? tr.right * (-1.2f * pullLimit) : Vector3.zero);
                if (haveTarget && offNose < 45f)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: back on the target, {targetDist:0} m; hunting again.");
                    NextPhase(run, 0);
                }
                else if (t > 12f || !haveTarget) run.BlendStart = now;
                return backOm;
            }

            // Pursue (phase 0).
            bool slow = speed < corner * 0.6f;
            Vector3 aim = lookDir;
            float closingT = 0f;
            if (haveTarget)
            {
                Vector3 tv = run.Target.rb != null ? run.Target.rb.linearVelocity : Vector3.zero;
                Vector3 los = (run.Target.transform.position - a.transform.position).normalized;
                closingT = -Vector3.Dot(tv - vel, los);
                // Too close and closing fast: lag pursuit, aim behind them so as not to fly past into their sights.
                if (targetDist < 400f && closingT > 60f)
                    aim = (run.Target.transform.position - tv * 0.6f - a.transform.position).normalized;
                else if (targetDist < 2000f && a.radarAlt > 1200f)
                {
                    float offT = Vector3.Angle(fwd, aim);
                    string yoyo = null;
                    if (closingT > 40f && offT > 25f && offT < 100f) { aim = (aim + Vector3.up * 0.35f).normalized; yoyo = "high"; }
                    else if (closingT < -15f && offT > 20f && offT < 80f) { aim = (aim - Vector3.up * 0.3f).normalized; yoyo = "low"; }
                    if (yoyo != null && run.YoyoLogged != yoyo)
                    {
                        run.YoyoLogged = yoyo;
                        Plugin.Log.LogInfo($"{Name(a)}: {yoyo} yo-yo on {Name(run.Target)}, {targetDist:0} m, closing {closingT:0} m/s, {offT:0} deg off.");
                    }
                }

                // Merge: passing close and fast, pick the circle. Turning toward their tail (two-circle) suits a jet
                // that turns faster; turning away first (one-circle) suits one with the tighter radius only.
                if (!run.MergeChosen && targetDist < 1500f && offNose > 70f && closingT > 100f)
                {
                    run.MergeChosen = true;
                    var mp = EnergyPicture.Compare(a, run.Target);
                    float rOurs = TurnRadius(a, profile), rTheirs = TurnRadius(run.Target, Settings.AirframeProfiles.Value ? Profiles.For(run.Target) : null);
                    bool oneCircle = !mp.OutTurns && rOurs < rTheirs * 0.9f;
                    if (oneCircle) run.OneCircleUntil = now + 3.5f;
                    Plugin.Log.LogInfo($"{Name(a)}: merge with {Name(run.Target)}: {(oneCircle ? "one-circle" : "two-circle")} " +
                                       $"(radius {rOurs:0} m against {rTheirs:0} m; {mp}).");
                }
                if (now < run.OneCircleUntil)
                {
                    Vector3 right = tr.right;
                    aim = (aim - 2f * right * Vector3.Dot(aim, right)).normalized; // the mirror turn: away from them
                }
            }

            // Pincer: a flight mate nearer the same target takes it head on; this one swings to the far flank
            // until 1.5 km out, so the target cannot turn into both.
            if (haveTarget && targetDist > 1500f)
            {
                Aircraft nearer = null;
                float nearerDist = targetDist;
                foreach (var m in Flight.Mates(a))
                {
                    if (m == null || m.disabled) continue;
                    if (!Runs.TryGetValue(m, out var mr) || mr.Kind != Kind.Hunt || mr.Target != run.Target) continue;
                    float d = Vector3.Distance(m.transform.position, run.Target.transform.position);
                    if (d < nearerDist) { nearerDist = d; nearer = m; }
                }
                if (nearer != null)
                {
                    Vector3 tPos = run.Target.transform.position;
                    Vector3 mateLine = tPos - nearer.transform.position;
                    mateLine.y = 0f;
                    Vector3 flank = Vector3.Cross(Vector3.up, mateLine.sqrMagnitude > 1f ? mateLine.normalized : fwd);
                    float sgn = Mathf.Sign(Vector3.Dot(a.transform.position - tPos, flank));
                    if (sgn == 0f) sgn = 1f;
                    Vector3 point = tPos + flank * sgn * Mathf.Min(targetDist * 0.4f, 1500f) * Mathf.Clamp01((targetDist - 1500f) / 1500f);
                    Vector3 flankDir = point - a.transform.position;
                    if (flankDir.sqrMagnitude > 1f)
                    {
                        aim = flankDir.normalized;
                        if (!run.PincerLogged)
                        {
                            run.PincerLogged = true;
                            Plugin.Log.LogInfo($"{Name(a)}: pincer with {Name(nearer)}, swinging {(sgn > 0 ? "right" : "left")} flank on {Name(run.Target)}.");
                        }
                    }
                }
            }

            if (haveTarget) Shots.OnTarget(a, run.Target, fwd, lookDir, targetDist, offNose, ref run.BestAim);

            float off = Vector3.Angle(fwd, aim);
            Vector3 om;
            if (off > 10f)
            {
                // Roll the lift vector onto the target, then pull as hard as the jet takes.
                Vector3 wantUp = aim - fwd * Vector3.Dot(aim, fwd);
                Vector3 rollW = wantUp.sqrMagnitude > 1e-4f ? Api.Turn(up, wantUp.normalized, 5f, 4f) : Vector3.zero;
                rollW = fwd * Vector3.Dot(rollW, fwd);
                float liftOff = wantUp.sqrMagnitude > 1e-4f ? Vector3.Angle(up, wantUp) : 0f;
                float maxRate = (targetDist > 2500f ? 0.9f : targetDist > 1200f ? 1.8f : 3f) * (profile?.HuntRateScale ?? 1f);
                float pitchRate = Mathf.Min(off * Mathf.Deg2Rad * 3f, maxRate) * pullLimit;
                // Energy floor: scale the pull down as speed drops toward the airframe's floor. Against a jet that
                // out-turns us never bleed into a slow turning fight; against one we out-turn, the turn is ours.
                float floor = profile?.EnergyFloor ?? 0.55f;
                if (haveTarget)
                {
                    var pic = EnergyPicture.Compare(a, run.Target);
                    if (pic.OutTurned) floor = Mathf.Max(floor, 0.72f);
                    else if (pic.OutTurns) floor = Mathf.Min(floor, 0.5f);
                }
                float energy = Mathf.Clamp01((speed - corner * floor) / (corner * 0.3f));
                if (off > 20f) pitchRate *= Mathf.Lerp(0.35f, 1f, energy);
                if (liftOff > 70f) pitchRate *= 0.3f; // roll first, then pull
                if (aoa > aoaCap) pitchRate *= Mathf.Clamp01(1f - (aoa - aoaCap) / 6f);
                om = rollW + tr.right * -pitchRate;
            }
            else
            {
                om = Api.Turn(fwd, aim, 5f, 1.5f); // fine tracking for the shot
            }

            throttle = targetDist < 600f && closingT > 80f ? 0.5f : 1f;
            if ((profile?.Guns ?? 1) == 0 && targetDist < 1500f && closingT > 0f) throttle = targetDist < 900f ? 0f : 0.4f;

            // Never chase into the ground.
            if (a.radarAlt < 500f || (vel.y < -30f && a.radarAlt < -vel.y * 8f))
            {
                Plugin.Log.LogInfo($"{Name(a)}: hunt broken off, ground {a.radarAlt:0} m away.");
                NextPhase(run, Recover);
                return om;
            }
            if (run.BlendStart < 0f && HuntOver(run, haveTarget, targetDist, offNose, t))
            {
                bool passedBehind = haveTarget && offNose > 110f && targetDist < HuntDropRange;
                var pic = haveTarget ? EnergyPicture.Compare(a, run.Target) : default;
                bool extend = haveTarget && (((profile?.ExtendAndReengage ?? false) && !pic.OutTurns) || pic.OutTurned);
                if (passedBehind && extend)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: target behind at {targetDist:0} m; extending to come back ({profile?.Style}; {pic}).");
                    NextPhase(run, 1);
                }
                else if (slow) NextPhase(run, Recover);
                else run.BlendStart = now;
            }
            return om;
        }

        private static bool HuntOver(Run run, bool haveTarget, float targetDist, float off, float t)
        {
            if (!haveTarget || t > HuntMaxSeconds) return true;
            return targetDist > HuntDropRange || off > 110f;
        }

        private static float TurnRadius(Aircraft x, AirframeProfile p)
        {
            float corner = Api.CornerSpeed(x);
            float rate = Mathf.Max(p?.SustainedTurn ?? 14f, 1f) * Mathf.Deg2Rad;
            return corner / rate;
        }

        // ---- crank / drag / pump ---------------------------------------------------------------------

        private static Vector3 DriveCrank(Aircraft a, Run run, Transform tr, Vector3 fwd, Vector3 up, Vector3 vel, float speed, float aoa,
            float corner, AirframeProfile profile, float pullLimit, bool haveTarget, float targetDist, Vector3 lookDir, float offNose,
            float t, float now, ref float throttle)
        {
            Vector3 om;
            if (run.Phase == 0)
            {
                LongShot(a, run, fwd);
                Vector3 bearing = haveTarget ? run.Target.transform.position - a.transform.position : fwd;
                bearing.y = 0f;
                if (bearing.sqrMagnitude < 1f) bearing = Api.FlatOf(vel, fwd);
                Vector3 crank = Quaternion.AngleAxis(55f * run.Side, Vector3.up) * bearing.normalized;
                float drop = a.radarAlt > 2500f ? 0.08f : a.radarAlt < 1200f ? -0.05f : 0f;
                Vector3 want = (crank + Vector3.down * drop).normalized;
                Vector3 wantUp = want - fwd * Vector3.Dot(want, fwd);
                Vector3 rollW = wantUp.sqrMagnitude > 1e-3f ? Api.Turn(up, wantUp.normalized, 3f, 2.5f) : Vector3.zero;
                rollW = fwd * Vector3.Dot(rollW, fwd);
                float offWant = Vector3.Angle(fwd, want);
                bool rolled = wantUp.sqrMagnitude < 1e-3f || Vector3.Angle(up, wantUp) < 45f;
                om = offWant < 6f ? Api.Turn(fwd, want, 2f, 0.5f) + Api.KeepUp(fwd, up, 1.5f)
                                  : rollW + (rolled ? tr.right * -Mathf.Min(offWant * Mathf.Deg2Rad * 1.5f, 1f) * pullLimit : Vector3.zero);
                float aspectNow = haveTarget ? Vector3.Angle(run.Target.transform.forward, a.transform.position - run.Target.transform.position) : 180f;
                float dragAt = DragRange(run.Target);
                if (!haveTarget || targetDist < 4000f || aspectNow > 70f || now - run.Start > 60f || a.radarAlt < 700f)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: crank done after {now - run.Start:0.0} s, bandit {targetDist:0} m, {aspectNow:0} deg off its nose.");
                    NextPhase(run, Recover);
                }
                else if (targetDist < dragAt && aspectNow < 35f && t > 2f)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: dragging, bandit {targetDist:0} m (its missiles reach about {dragAt / 0.6f:0} m).");
                    run.Side = targetDist; // remembered: the drag ends once the range has opened past it
                    NextPhase(run, 1);
                }
                return om;
            }
            if (run.Phase == 1)
            {
                // Drag: tail to the bandit, full power, a little lower, until the range opens.
                Vector3 away = haveTarget ? a.transform.position - run.Target.transform.position : fwd;
                away.y = 0f;
                if (away.sqrMagnitude < 1f) away = Api.FlatOf(vel, fwd);
                away.Normalize();
                float drop = a.radarAlt > 2500f ? 0.12f : a.radarAlt < 1200f ? 0f : 0.05f;
                Vector3 want = (away + Vector3.down * drop).normalized;
                om = Api.Turn(fwd, want, 2.5f, 2f) + Api.KeepUp(fwd, up, 2f);
                if (haveTarget) Shots.Parthian(a, run.Target);
                float aspectNow = haveTarget ? Vector3.Angle(run.Target.transform.forward, a.transform.position - run.Target.transform.position) : 0f;
                if (!haveTarget || a.radarAlt < 600f || now - run.Start > 60f) NextPhase(run, Recover);
                else if (targetDist > run.Side + 2000f || aspectNow > 60f || t > 12f)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: pumping back in, bandit {targetDist:0} m, {aspectNow:0} deg off its nose.");
                    NextPhase(run, 2);
                }
                return om;
            }
            // Pump: back round onto the bandit, then crank again (or the hunt takes it close in).
            {
                Vector3 wantUp = lookDir - fwd * Vector3.Dot(lookDir, fwd);
                Vector3 rollW = wantUp.sqrMagnitude > 1e-4f ? Api.Turn(up, wantUp.normalized, 4f, 3f) : Vector3.zero;
                rollW = fwd * Vector3.Dot(rollW, fwd);
                bool rolled = wantUp.sqrMagnitude < 1e-4f || Vector3.Angle(up, wantUp) < 60f;
                om = rollW + (rolled ? tr.right * (-1.2f * pullLimit) : Vector3.zero);
                if (!haveTarget || a.radarAlt < 600f || now - run.Start > 60f) NextPhase(run, Recover);
                else if (offNose < 40f)
                {
                    if (targetDist < 4500f) NextPhase(run, Recover);
                    else
                    {
                        Vector3 rel = run.Target.transform.position - a.transform.position;
                        run.Side = Vector3.Dot(Vector3.Cross(Vector3.up, a.transform.forward), rel) > 0f ? -1f : 1f;
                        NextPhase(run, 0);
                    }
                }
                return om;
            }
        }

        private static void LongShot(Aircraft a, Run run, Vector3 fwd)
        {
            if (run.Target == null || run.Target.disabled) return;
            Vector3 rel = run.Target.transform.position - a.transform.position;
            float dist = rel.magnitude;
            if (Vector3.Angle(fwd, rel) > 20f || Threat.FriendlyInLine(a, fwd, dist)) return;
            var station = Shots.AamStation(a, dist, 0.9f, 0f, out var info);
            if (station == null) return;
            if (Shots.FireAt(a, station, run.Target))
                Plugin.Log.LogInfo($"{Name(a)}: long shot, {info.weaponName} at the bandit {dist:0} m.");
        }

        private static float DragRange(Aircraft bandit)
        {
            if (bandit?.weaponStations == null) return 0f;
            float range = 0f;
            for (int i = 0; i < bandit.weaponStations.Count; i++)
            {
                var s = bandit.weaponStations[i];
                if (s?.WeaponInfo != null && s.Ammo > 0 && Threat.IsAirToAirMissile(s.WeaponInfo))
                    range = Mathf.Max(range, s.WeaponInfo.targetRequirements.maxRange);
            }
            return range > 0f ? Mathf.Min(range * 0.6f, 10000f) : 0f;
        }

        // ---- bait ------------------------------------------------------------------------------------

        private static Vector3 DriveBait(Aircraft a, Run run, Transform tr, Vector3 fwd, Vector3 up, Vector3 vel, float speed, float pullLimit, float t, ref float throttle)
        {
            var chaser = run.Target;
            Vector3 toFace = run.RidgeFace - a.transform.position;
            toFace.y = 0f;
            float faceDist = toFace.magnitude;
            float h = run.RidgeCrest + 60f - a.transform.position.y;
            float n = Mathf.Min(Stress.SafeG(a, Settings.AirframeProfiles.Value ? Profiles.For(a) : null), 9f) * 0.85f;
            float r = speed * speed / (Mathf.Max(n, 2f) * 9.81f);
            float need = h <= 0f ? 0f : h < r ? Mathf.Sqrt(r * r - (r - h) * (r - h)) : r;
            if (run.Phase == 0)
            {
                bool chasing = chaser != null && !chaser.disabled &&
                               Vector3.Distance(chaser.transform.position, a.transform.position) < 2500f &&
                               Vector3.Angle(chaser.transform.forward, a.transform.position - chaser.transform.position) < 35f;
                if (!chasing && t > 1f) { NextPhase(run, Recover); return Vector3.zero; }
                Vector3 level = toFace.sqrMagnitude > 1f ? toFace.normalized : Api.FlatOf(fwd, fwd);
                Vector3 om = Api.KeepUp(fwd, up, 3f) + Api.Turn(fwd, level, 1.2f);
                throttle = 1f;
                if (faceDist <= need * run.BaitMargin + speed * 0.3f || faceDist < 300f)
                {
                    Plugin.Log.LogInfo($"{Name(a)}: bait: pulling up {faceDist:0} m from the ridge (needs {need:0} m at {n:0.0} g, {speed * 3.6f:0} km/h).");
                    NextPhase(run, 1);
                }
                return om;
            }
            Vector3 pull = Api.KeepUp(fwd, up, 3f) + tr.right * (-2.6f * pullLimit);
            throttle = 1f;
            float gamma = Mathf.Asin(Mathf.Clamp(vel.y / Mathf.Max(speed, 1f), -1f, 1f));
            float pathAtFace = a.transform.position.y + Mathf.Tan(gamma) * Mathf.Max(faceDist, 0f);
            if ((a.transform.position.y > run.RidgeCrest + 40f && vel.y > 0f) || (pathAtFace > run.RidgeCrest + 80f && gamma > 0.2f) || t > 6f)
                NextPhase(run, Recover);
            return pull;
        }

        // ---- post-stall ------------------------------------------------------------------------------

        private static Vector3 DriveCobra(Aircraft a, Run run, Transform tr, Vector3 fwd, Vector3 up, Vector3 vel, float speed, float aoa,
            float corner, AirframeProfile profile, float pullLimit, bool haveTarget, float targetDist, Vector3 lookDir, float offNose, float t,
            ref float throttle, ref bool postStall)
        {
            if (run.Phase == 0)
            {
                // Wings level, bleed off speed at idle if it came in fast.
                Vector3 om = Api.KeepUp(fwd, up, 3f) + Api.Turn(fwd, Api.FlatOf(vel, fwd), 0.5f);
                bool fast = speed > CobraEntry && t < BleedLimit;
                throttle = fast ? 0f : 0.4f;
                if (!fast && (Api.BankAngle(fwd, up) < 12f || t > 0.6f)) NextPhase(run, 1);
                return om;
            }
            if (run.Phase == 1)
            {
                // Snap the nose up past 90 deg AoA.
                postStall = true;
                throttle = 0.5f;
                Vector3 om = Api.KeepUp(fwd, up, 2f) + tr.right * (-2.6f * pullLimit);
                if (aoa > 95f || t > 1.3f) NextPhase(run, 2);
                return om;
            }
            if (run.Phase == 2)
            {
                // Drop it back; if the pursuer has gone past, go after it.
                postStall = true;
                throttle = 1f;
                Vector3 om = Api.KeepUp(fwd, up, 2f) + tr.right * (2.2f * pullLimit);
                if (aoa < 25f || t > 1.6f)
                {
                    if (haveTarget && targetDist < 3000f && offNose < 120f)
                    {
                        Plugin.Log.LogInfo($"{Name(a)}: pursuer overshot, {offNose:0} deg off the nose at {targetDist:0} m; going after it.");
                        NextPhase(run, 3);
                    }
                    else NextPhase(run, Recover);
                }
                return om;
            }
            // Phase 3: pursue the overshooting pursuer.
            Shots.OnTarget(a, run.Target, fwd, lookDir, targetDist, offNose, ref run.BestAim);
            {
                Vector3 om = Api.Turn(fwd, lookDir, 4f, 3f) + Api.KeepUp(fwd, up, 0.8f);
                if (t > 3f || offNose > 130f || !haveTarget) NextPhase(run, Recover);
                return om;
            }
        }

        private static Vector3 DriveKulbit(Aircraft a, Run run, Vector3 fwd, Vector3 up, Vector3 lookDir, float offNose, float t, ref bool postStall)
        {
            postStall = true;
            if (run.Phase == 0)
            {
                // Snap onto the target.
                Vector3 om = Api.Turn(fwd, lookDir, 4f, 3f) + Api.KeepUp(fwd, up, 0.8f);
                if (offNose < 6f || t > 1.4f) NextPhase(run, 1);
                return om;
            }
            // Hold it there for the shot.
            Vector3 om2 = Api.Turn(fwd, lookDir, 3f, 2f) + Api.KeepUp(fwd, up, 0.8f);
            if (run.Target != null && !run.Target.disabled)
            {
                float d = Vector3.Distance(run.Target.transform.position, a.transform.position);
                Shots.OnTarget(a, run.Target, fwd, lookDir, d, offNose, ref run.BestAim);
            }
            if (t > 0.7f) NextPhase(run, Recover);
            return om2;
        }

        // ---- helpers ---------------------------------------------------------------------------------

        private static Vector3 Lead(Unit target, Vector3 from, float seconds)
        {
            Vector3 p = target.transform.position + (target.rb != null ? target.rb.linearVelocity * seconds : Vector3.zero);
            Vector3 dir = p - from;
            return dir.sqrMagnitude > 1e-4f ? dir.normalized : Vector3.forward;
        }

        private static int AmmoLeft(Aircraft a)
        {
            int n = 0;
            if (a?.weaponStations != null)
                for (int i = 0; i < a.weaponStations.Count; i++)
                {
                    var s = a.weaponStations[i];
                    if (s != null && !s.Cargo) n += s.Ammo;
                }
            return n;
        }

        private static int MissilesLeft(Aircraft a)
        {
            int n = 0;
            if (a?.weaponStations != null)
                for (int i = 0; i < a.weaponStations.Count; i++)
                {
                    var s = a.weaponStations[i];
                    if (s?.WeaponInfo != null && !s.WeaponInfo.gun && !s.Cargo) n += s.Ammo;
                }
            return n;
        }

        private static string Name(Unit u)
        {
            if (u == null) return "unknown";
            if (u.definition != null && !string.IsNullOrEmpty(u.definition.unitName)) return u.definition.unitName;
            return u.name;
        }
    }
}
