using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Flying the flight. The stock autopilot only aims at a point, which holds a slot to within a few hundred
    /// metres; here, from the FilterInputs hook, through the mod's rate controller:
    /// - Wingman slot keeping: fly the slot's velocity (the lead's, plus the swing of the slot round the lead as it
    ///   turns) plus a capped pull toward the slot (25 m/s near it, 70 m/s far out), nose compensated for AoA,
    ///   throttle trimmed on the lead's, idle and speed brake when overshooting; hands back beyond 3 km, if the lead
    ///   pulls hard, or near the ground.
    /// - Lead ingress: straight for the lead's target at 90% of cruise throttle, holding entry height, banking no
    ///   more than 30 deg, so the wingmen (an outside slot flies a wider circle) can stay with it. The stock attack
    ///   AI is skipped while the flight holds formation, so it does not start shooting or maneuvering early.
    /// - Break split: 3 s after the break each wingman flies its split heading at full power (unless a missile is
    ///   close, which comes first).
    /// - Deconfliction: always on for flight mates - anything predicted to reach a 25 m miss inside 2.5 s (or inside
    ///   50 m and closing fast) is turned away from, toward vertical separation.
    /// </summary>
    internal static class Formation
    {
        private const float TakeOverWithin = 2500f, ReleaseBeyond = 3000f;

        private sealed class LeadPlan
        {
            public float Speed, Altitude;
        }

        private static readonly HashSet<Aircraft> InSlot = new HashSet<Aircraft>();
        private static readonly Dictionary<Aircraft, LeadPlan> Plans = new Dictionary<Aircraft, LeadPlan>();
        private static readonly Dictionary<Aircraft, float> NextDeconflictLog = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextTrace = new Dictionary<Aircraft, float>();

        internal static int CollisionsAvoided;

        internal static void Reset()
        {
            InSlot.Clear();
            Plans.Clear();
            NextDeconflictLog.Clear();
            NextTrace.Clear();
            CollisionsAvoided = 0;
        }

        /// <summary>True while the flight holds formation (either lead or wing).</summary>
        internal static bool Holding(Aircraft a)
        {
            var g = Flight.GroupFor(a);
            return g != null && g.Holding;
        }

        // ---- per-step entry points ------------------------------------------------------------------

        /// <summary>Deconfliction between flight mates; true when it is flying the jet this step.</summary>
        private static readonly List<Aircraft> MateBuffer = new List<Aircraft>(8);

        internal static bool Deconflict(Aircraft a)
        {
            if (a == null || a.rb == null || !Settings.Formation.Value) return false;
            int mateCount = Flight.MatesInto(a, MateBuffer);
            if (mateCount == 0) return false;
            Aircraft worst = null;
            float worstTime = float.MaxValue;
            Vector3 worstRel = Vector3.zero;
            Vector3 vel = Api.Velocity(a);
            for (int i = 0; i < MateBuffer.Count; i++)
            {
                var other = MateBuffer[i];
                if (other == null || other.disabled || other.rb == null) continue;
                Vector3 rel = other.transform.position - a.transform.position;
                float d = rel.magnitude;
                if (d > 150f || d < 0.1f) continue;
                float closing = -Vector3.Dot(other.rb.linearVelocity - vel, rel / d);
                if (closing <= 0f) continue;
                float time = (d - 25f) / closing; // to a 25 m miss
                if (time < 2.5f || (d < 50f && closing > 3f))
                    if (time < worstTime) { worst = other; worstTime = time; worstRel = rel; }
            }
            if (worst == null) return false;
            Vector3 away = -worstRel.normalized;
            float vertical = worstRel.y > 0f ? -1f : 1f;
            Vector3 escape = (away + Vector3.up * vertical * 0.8f).normalized;
            if (a.radarAlt < 300f && escape.y < 0f) escape.y = 0.2f;
            float now = Time.time;
            if (!NextDeconflictLog.TryGetValue(a, out float next) || now >= next)
            {
                NextDeconflictLog[a] = now + 2f;
                CollisionsAvoided++;
                Plugin.Log.LogInfo($"{Name(a)}: avoiding {Name(worst)} {worstRel.magnitude:0} m away, {Mathf.Max(0f, worstTime):0.0} s from collision.");
            }
            Steer(a, vel + escape * 60f, 1f, 0f, 80f, 0f);
            return true;
        }

        /// <summary>The 3 s split after a break: full power along the split heading.</summary>
        internal static bool Split(Aircraft a)
        {
            if (a?.rb == null || !Flight.TryGetSplit(a, out var dir)) return false;
            if (Threat.Inbound(a, out var m, out float dist, out _, out _) && dist < 2500f) return false; // a missile close by comes first
            Steer(a, dir * Mathf.Max(a.speed, 150f), 1f, 0f, 70f, 0f);
            return true;
        }

        /// <summary>Wingman: hold the slot. False when the stock autopilot has it.</summary>
        internal static bool Fly(Aircraft a)
        {
            if (!Settings.Formation.Value) return false;
            if (!Flight.TryGetSlot(a, out var leader, out var offset) || a.rb == null || leader.rb == null) { InSlot.Remove(a); return false; }

            Vector3 lv = leader.rb.linearVelocity;
            Vector3 fwdFlat = Flight.FlatForward(leader, leader.transform.forward);
            Vector3 rightFlat = Vector3.Cross(Vector3.up, fwdFlat).normalized;
            Vector3 slot = leader.transform.position + rightFlat * offset.x + Vector3.up * offset.y - fwdFlat * offset.z;
            Vector3 error = slot - a.transform.position;
            float dist = error.magnitude;
            bool holding = InSlot.Contains(a);
            if (dist > (holding ? ReleaseBeyond : TakeOverWithin) || leader.gForce > 3.5f || a.radarAlt < 300f)
            {
                InSlot.Remove(a);
                return false;
            }
            if (!holding)
            {
                InSlot.Add(a);
                Plugin.Log.LogInfo($"{Name(a)}: in close formation on {Name(leader)}, {dist:0} m from the slot.");
            }

            // Wanted velocity: the slot's own (the lead's, plus the swing of the slot round the lead as it turns: an
            // outside slot has further to go) and a capped pull toward it.
            float headingRate = Vector3.Dot(leader.rb.angularVelocity, Vector3.up);
            Vector3 slotVel = lv + Vector3.Cross(Vector3.up * headingRate, slot - leader.transform.position);
            Vector3 correction = Vector3.ClampMagnitude(error * 0.3f, Mathf.Lerp(25f, 70f, Mathf.InverseLerp(300f, 1500f, dist)));
            // Keep clear of the rest of the flight.
            foreach (var other in Flight.Mates(a))
            {
                if (other == null || other.disabled) continue;
                Vector3 away = a.transform.position - other.transform.position;
                float d = away.magnitude;
                if (d < 30f && d > 0.1f) correction += away / d * (30f - d) * 0.8f;
            }
            Vector3 want = slotVel + correction;
            if (want.sqrMagnitude < 1f) return false;
            float leadThrottle = leader.GetInputs() != null ? leader.GetInputs().throttle : 0.8f;
            Steer(a, want, leadThrottle, lv.magnitude, 60f, dist);
            return true;
        }

        /// <summary>Lead: calm ingress toward its target (or straight ahead), holding entry height.</summary>
        internal static bool FlyLead(Aircraft a)
        {
            if (!Settings.Formation.Value || a.rb == null) { Plans.Remove(a); return false; }
            if (!Flight.IsLead(a) || !Flight.Holding(a)) { Plans.Remove(a); return false; }
            if (!TryGoal(a, out Vector3 goal)) { Plans.Remove(a); return false; }
            if (!Plans.TryGetValue(a, out var plan))
            {
                plan = new LeadPlan { Speed = Mathf.Max(a.speed, 150f), Altitude = a.transform.position.y };
                if (Plans.Count > 64) PrunePlans();
                Plans[a] = plan;
            }
            Vector3 to = goal - a.transform.position;
            to.y = 0f;
            if (to.sqrMagnitude < 1f) return false;
            float climb = Mathf.Clamp((plan.Altitude - a.transform.position.y) * 0.08f, -15f, 15f);
            if (a.radarAlt < 600f) climb = Mathf.Max(climb, 10f);
            Vector3 want = to.normalized * plan.Speed + Vector3.up * climb;
            float cruise = Cruise(a);
            Steer(a, want, cruise * 0.9f, 0f, 30f, 0f);
            var inputs = a.GetInputs();
            if (inputs != null && inputs.throttle > cruise * 0.9f) inputs.throttle = cruise * 0.9f;
            return true;
        }

        private static void PrunePlans()
        {
            List<Aircraft> dead = null;
            foreach (var key in Plans.Keys)
            {
                if (key != null) continue;
                dead ??= new List<Aircraft>();
                dead.Add(key);
            }
            if (dead != null)
                foreach (var k in dead) Plans.Remove(k);
        }

        private static float Cruise(Aircraft a)
        {
            try
            {
                float c = a.GetAircraftParameters() != null ? a.GetAircraftParameters().cruiseThrottle : 0f;
                return c > 0.1f ? c : 0.85f;
            }
            catch { return 0.85f; }
        }

        /// <summary>Where the lead is heading: the side's known position of its stock target, else straight ahead.</summary>
        private static bool TryGoal(Aircraft a, out Vector3 goal)
        {
            goal = default;
            Unit target = Api.CombatTarget(Api.CombatState(a));
            if (target != null && !target.disabled && a.NetworkHQ != null)
            {
                try
                {
                    if (a.NetworkHQ.TryGetKnownPosition(target, out var known))
                    {
                        goal = known.ToLocalPosition();
                        return true;
                    }
                }
                catch { /* fall through */ }
            }
            Vector3 fwd = a.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-3f) return false;
            goal = a.transform.position + fwd.normalized * 10000f;
            return true;
        }

        // ---- bank-to-turn steering ------------------------------------------------------------------

        /// <summary>
        /// Flies a wanted velocity by bank-to-turn: the acceleration wanted (close the velocity error in about 2 s,
        /// at most 3 g) plus 1 g against gravity is the lift wanted. Roll the lift vector onto it, pitch at the rate
        /// that makes it (a / V), no rudder (sideways corrections cost drag the wingman cannot get back). Formation
        /// flying never goes inverted or negative; the pull fades past 12-18 deg AoA so it is never flown into a
        /// stall; the throttle follows the speed wanted, idle and speed brake when overshooting the slot.
        /// </summary>
        private static void Steer(Aircraft a, Vector3 want, float baseThrottle, float refSpeed, float maxBank, float dist)
        {
            Rigidbody rb = a.CockpitRB() != null ? a.CockpitRB() : a.rb;
            if (rb == null) return;
            Transform tr = rb.transform;
            Vector3 fwd = tr.forward, up = tr.up;
            Vector3 vel = a.rb.linearVelocity;
            float speed = Mathf.Max(vel.magnitude, 30f);
            Vector3 velDir = vel.sqrMagnitude > 1f ? vel.normalized : fwd;

            Vector3 accel = Vector3.ClampMagnitude((want - vel) * 0.5f, 30f);
            accel.y = Mathf.Clamp(accel.y, -0.6f * 9.81f, 1.5f * 9.81f);
            Vector3 lift = accel + Vector3.up * 9.81f;
            Vector3 liftUp = Vector3.RotateTowards(Vector3.up, lift.normalized, maxBank * Mathf.Deg2Rad, 0f);
            lift = liftUp * lift.magnitude;
            lift -= velDir * Vector3.Dot(lift, velDir); // only the part square to the flight path turns it
            Vector3 omega = Vector3.zero;
            if (lift.sqrMagnitude > 0.01f)
            {
                Vector3 liftDir = lift.normalized;
                Vector3 liftOnPlane = liftDir - fwd * Vector3.Dot(liftDir, fwd);
                if (liftOnPlane.sqrMagnitude > 1e-4f)
                {
                    Vector3 rollW = Api.Turn(up, liftOnPlane.normalized, 1.6f, 1.2f);
                    omega += fwd * Vector3.Dot(rollW, fwd);
                }
                Vector3 accelPerp = accel - velDir * Vector3.Dot(accel, velDir);
                Vector3 pathRate = Vector3.Cross(velDir, accelPerp) / speed;
                float rolledOff = Vector3.Angle(up, liftOnPlane);
                float pitchPart = Vector3.Dot(pathRate, tr.right) * Mathf.Clamp01(1.5f - rolledOff / 60f);
                float aoaNow = Api.AoA(a);
                if (pitchPart < 0f) pitchPart *= Mathf.Clamp01((18f - aoaNow) / 6f);
                float yawPart = Vector3.Dot(pathRate, up) * 0.3f;
                omega += tr.right * Mathf.Clamp(pitchPart, -0.6f, 0.6f) + up * yawPart;
            }

            float speedError = want.magnitude - vel.magnitude;
            float throttle = Mathf.Clamp(baseThrottle + speedError * 0.06f, 0f, 1f);
            if (vel.magnitude < refSpeed - 14f) throttle = 1f;
            Controller.ApplyRates(a, omega, throttle, 1f);
            var inputs = a.GetInputs();
            bool overshooting = speedError < -15f;
            if (inputs != null)
            {
                if (overshooting) inputs.throttle = 0f;
                inputs.brake = overshooting ? 1f : 0f;
            }
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
