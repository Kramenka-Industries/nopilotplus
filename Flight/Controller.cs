using System;
using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Body-rate flight control for AI aircraft. The control surfaces are written after the game's own filter, so
    /// every limit here is the mod's responsibility:
    /// - pitch rate is capped at the rate that makes a safe g at the present speed while the wing is flying (or at
    ///   high speed, where any AoA is a large load), so an airframe is never asked for a pull it will not survive;
    /// - rudder and roll authority fall with dynamic pressure above 170 m/s (inertia coupling at high speed);
    /// - attitude helpers turn the aircraft toward a direction, roll its lift vector onto a target, and pull up.
    /// The FilterInputs hook runs ground-rush pull-ups now and hosts defensive and fighting manoeuvres in later phases.
    /// </summary>
    internal static class Controller
    {
        private static readonly Dictionary<Aircraft, float> PullUpUntil = new Dictionary<Aircraft, float>();

        internal static void Reset()
        {
            PullUpUntil.Clear();
        }

        /// <summary>Called from the Aircraft.FilterInputs postfix, after the game's fly-by-wire has run.</summary>
        internal static void Hook(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.RateControl.Value) return;
            try
            {
                if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a) || Api.OnGround(a)) return;
                float now = Time.time;
                if (Settings.StressGovernor.Value && Stress.GroundRush(a, out float need))
                {
                    if (!PullUpUntil.TryGetValue(a, out float until) || until < now)
                    {
                        Plugin.Log.LogInfo($"Pull-up {Name(a)}: {a.radarAlt:0} m above the ground or sea, pull-out needs about {need:0} m at {a.speed * 3.6f:0} km/h.");
                        Defence.Abort(a, "ground rush");
                    }
                    PullUpUntil[a] = now + 2.5f;
                }
                if (!PullUpUntil.TryGetValue(a, out float pullUntil)) return;
                if (now < pullUntil)
                {
                    PullUp(a);
                    return;
                }
                PullUpUntil.Remove(a);
            }
            catch (Exception ex)
            {
                PullUpUntil.Remove(a);
                Plugin.Log.LogWarning("Flight control failed, handing back to the AI: " + ex.Message);
            }
        }

        /// <summary>
        /// Wings level, nose up at the best flying AoA: a dive pull-out. Uses nearly all the structure takes
        /// (RushG) rather than the everyday margin, because the alternative is the ground.
        /// </summary>
        private static void PullUp(Aircraft a)
        {
            Vector3 fwd = a.transform.forward;
            Vector3 up = a.transform.up;
            Vector3 vel = Api.Velocity(a);
            Vector3 skyUp = Vector3.up - fwd * Vector3.Dot(Vector3.up, fwd);
            if (skyUp.sqrMagnitude < 1e-3f) skyUp = up;
            skyUp.Normalize();
            Vector3 roll = Api.Turn(up, skyUp, 5f, 5f);
            roll = fwd * Vector3.Dot(roll, fwd);
            float misalign = Vector3.Angle(up, skyUp);
            float pull = Stress.StressOf(a) > 0.92f ? 0.6f : 1f;
            // Best-lift AoA, about 18 deg: pulling past the stall only sinks (a full pitch-rate demand stalls the
            // wing and the jet mushes into the sea at 1 g). Past it, ease off.
            float aoa = Api.AoA(a);
            float gate = Mathf.Clamp((18f - aoa) / 8f, -0.4f, 1f);
            Vector3 omega = roll + a.transform.right * (-2.6f * pull * gate * (misalign > 100f ? 0.3f : 1f));
            float throttle = a.speed > 900f / 3.6f ? 0f : 1f;
            ApplyRates(a, omega, throttle, 1f, emergency: true);
        }

        /// <summary>
        /// Flies the given world angular velocity: body-rate targets, then surface commands with the game's
        /// fly-by-wire signs (pitch and yaw = -K (rate - target), roll = +K (rate - target)), blended over what the AI
        /// asked for by <paramref name="k"/> (1 = all ours). Also used by the flight-test survey.
        /// </summary>
        internal static void ApplyRates(Aircraft a, Vector3 omega, float throttle, float k = 1f, bool emergency = false, bool postStall = false)
        {
            if (a == null || a.rb == null) return;
            var inputs = a.GetInputs();
            if (inputs == null) return;
            Rigidbody rb = a.CockpitRB() ?? a.rb;
            Transform tr = rb.transform;
            Vector3 target = tr.InverseTransformDirection(omega);
            bool survey = Survey.IsSubject(a);
            float rollCap = survey ? 10f : 5f;
            target = new Vector3(Mathf.Clamp(target.x, -3f, 3f), Mathf.Clamp(target.y, -2f, 2f), Mathf.Clamp(target.z, -rollCap, rollCap));

            float fast = a.rb.linearVelocity.magnitude;
            // Predictive g cap: pitch rate times speed is the load, so cap the commanded rate at the one that makes a
            // safe g now, before a joint is overloaded (a governor alone reacts too late at high speed: 3 rad/s at
            // 250 m/s asks for 75 g). Applied in every manoeuvre except an explicit post-stall one: gating the cap on
            // "AoA under 25 deg or fast" left a slow jet past 25 deg AoA with no cap at all, which is how a break at
            // low speed pulled to a stall. Slow jets cannot pull 9 g either: the AoA governor of each manoeuvre and
            // the airframe's own lift bound the real turn, and the cap keeps the request sane meanwhile. A survey
            // test jet uses the survey's own limit (the airframe's g limit and measured structure), never the
            // tactical pull limits: the test must not tear the airframe or leave its flight envelope.
            if (!postStall)
            {
                float allowed = survey ? Survey.SafeG(a)
                    : emergency ? Stress.RushG(a)
                    : Stress.SafeG(a, Settings.AirframeProfiles.Value ? Profiles.For(a) : null);
                float maxRate = allowed * 9.81f / Mathf.Max(fast, 40f);
                target.x = Mathf.Clamp(target.x, -maxRate, maxRate);
            }

            // Fast, rudder and roll are dangerous: full rudder at 1,300 km/h is a huge sideslip, and a 600 deg/s roll
            // can couple inertias. Above about 610 km/h the rudder authority falls with dynamic pressure and the roll
            // rate asked for with speed. The survey measures the airframe's own authority, so it bypasses this.
            float yawAuthority = 1f, rollMax = rollCap;
            if (fast > 170f && !survey)
            {
                float q = 170f / fast;
                yawAuthority = Mathf.Max(0.15f, q * q);
                rollMax = 5f * Mathf.Clamp(q, 0.35f, 1f);
                target.y *= yawAuthority;
                target.z = Mathf.Clamp(target.z, -rollMax, rollMax);
            }

            Vector3 rate = tr.InverseTransformDirection(rb.angularVelocity);
            float pitch = Mathf.Clamp(-3f * (rate.x - target.x), -1f, 1f);
            float yaw = Mathf.Clamp(-3f * (rate.y - target.y), -yawAuthority, yawAuthority);
            float rollCmd = Mathf.Clamp(1.2f * (rate.z - target.z), -1f, 1f);
            inputs.pitch = Mathf.Lerp(inputs.pitch, pitch, k);
            inputs.yaw = Mathf.Lerp(inputs.yaw, yaw, k);
            inputs.roll = Mathf.Lerp(inputs.roll, rollCmd, k);
            inputs.throttle = Mathf.Lerp(inputs.throttle, throttle, k);
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
