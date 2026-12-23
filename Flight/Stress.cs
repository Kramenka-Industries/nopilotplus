using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Structure governor. The game simulates an aircraft within camera range as jointed parts; a pull past what the
    /// joints take snaps a wing, and damage weakens joints further. Joint load is read live and modelled as
    /// g x (Kg + Kq x speed^2): the lowest recent reading gives the g at which the weakest joint goes at the present
    /// speed, and no pilot under this mod's control is ever asked for more than 70% of that. In simple physics there
    /// are no joints and the aircraft cannot break, so the profile's estimated limit stands in.
    /// </summary>
    internal static class Stress
    {
        private const float StructureMargin = 0.7f; // fly at most this share of the estimated break g
        private const float Emergency = 0.65f;      // joint load share at which the governor pulls back
        private const float MinG = 3f;              // never cap below this (a dive still has to be pulled out)
        private const float SpeedRef = 220f;        // m/s (790 km/h): slower readings count as taken here
        private const float EstimatedBreak = 1.5f;  // break g as a multiple of the stock g limit when nothing is measured

        internal sealed class Structure
        {
            public float Stress;        // highest joint load / break load this frame
            public float Kg, Kq, MaxKg, MaxKq;
            public float EstimateTime;
            public bool Logged;

            /// <summary>Estimated g at which the weakest joint goes at this speed (m/s); 0 = no estimate yet.</summary>
            public float BreakAt(float speed)
            {
                float k = Mathf.Max(Kg, Kq * speed * speed);
                return k > 0f ? 1f / k : 0f;
            }
        }

        private static readonly Dictionary<Aircraft, Structure> Structures = new Dictionary<Aircraft, Structure>();

        internal static void Reset() => Structures.Clear();

        /// <summary>
        /// The g an AI pilot may pull: the configured MaxPullG, 70% of the estimated break g if lower, and lower again
        /// while a joint is already loaded past 60%. Without a measurement, the airframe's estimated break g
        /// (1.5 x stock limit) stands in, capped by MaxPullG.
        /// </summary>
        internal static float SafeG(Aircraft aircraft, AirframeProfile profile)
        {
            float max = Settings.MaxPullG.Value;
            float g = max;
            if (aircraft != null && Structures.TryGetValue(aircraft, out var s))
            {
                float br = s.BreakAt(aircraft.speed);
                if (br > 0f) g = Mathf.Min(g, br * StructureMargin);
                if (s.Stress > 0.6f) g *= Mathf.Lerp(1f, 0.5f, Mathf.InverseLerp(0.6f, 0.9f, s.Stress));
                else if (br <= 0f && profile != null) g = Mathf.Min(g, profile.GLimit * EstimatedBreak * StructureMargin);
            }
            else if (profile != null)
            {
                // No reading yet (or simple physics): use the stock limit as an estimate of the break point.
                g = Mathf.Min(g, profile.GLimit * EstimatedBreak * StructureMargin);
            }
            return Mathf.Max(MinG, g);
        }

        /// <summary>
        /// Estimated g at which the weakest joint goes at a given speed (m/s), from the measured structure model;
        /// 0 when nothing has been measured (simple physics, or no joint has been loaded yet). Used by the
        /// flight-test survey to set one fixed g cap for the turn trial at the tested corner speed.
        /// </summary>
        internal static float BreakAt(Aircraft aircraft, float speed)
        {
            if (aircraft == null || aircraft.simplePhysics) return 0f;
            if (!Structures.TryGetValue(aircraft, out var s)) return 0f;
            return s.BreakAt(speed);
        }

        /// <summary>The stock g limit plus margin for a dive pull-out: 95% of breaking g (5-9 g), eased if a joint is loaded.</summary>
        internal static float RushG(Aircraft aircraft)
        {
            float g = 9f;
            if (aircraft != null && Structures.TryGetValue(aircraft, out var s))
            {
                float br = s.BreakAt(aircraft.speed);
                if (br > 0f) g = Mathf.Min(g, Mathf.Max(5f, br * 0.95f));
                if (s.Stress > 0.92f) g *= 0.75f;
            }
            return Mathf.Max(4f, g);
        }

        /// <summary>
        /// True when the aircraft is diving with too little height to pull out: the pull-out at 85% of the rush g,
        /// plus a second of reaction, needs more than two thirds of the height above the ground or sea.
        /// </summary>
        internal static bool GroundRush(Aircraft a, out float need)
        {
            need = 0f;
            if (a == null || a.rb == null) return false;
            Vector3 v = a.rb.linearVelocity;
            float speed = v.magnitude;
            if (speed < 50f) return false;
            float gamma = Mathf.Asin(Mathf.Clamp(-v.y / speed, -1f, 1f)); // dive angle, positive = nose down
            if (gamma < 2f * Mathf.Deg2Rad) return false;
            float n = Mathf.Clamp(RushG(a) * 0.85f, 4f, 12f);
            float r = speed * speed / (Mathf.Max(n - Mathf.Cos(gamma), 1f) * 9.81f);
            need = r * (1f - Mathf.Cos(gamma)) + speed * Mathf.Sin(gamma) * 1f;
            return a.radarAlt < need * 1.5f + 50f;
        }

        /// <summary>Highest joint load / break load measured this frame (0 before any reading or in simple physics).</summary>
        internal static float StressOf(Aircraft aircraft)
        {
            if (aircraft == null || aircraft.simplePhysics) return 0f;
            return Measure(aircraft).Stress;
        }

        /// <summary>
        /// Reads every aero part joint's load against its break limit, updates the worst-reading model (1%/s decay to
        /// 90% of the worst reading, so one spike does not cap the airframe for good), and logs the estimate once.
        /// </summary>
        internal static Structure Measure(Aircraft aircraft)
        {
            if (!Structures.TryGetValue(aircraft, out var s))
            {
                if (Structures.Count > 64) Api.Prune(Structures);
                s = new Structure();
                Structures[aircraft] = s;
            }
            float worst = Api.WorstJointStress(aircraft);
            s.Stress = worst;

            float now = Time.time;
            float decay = 1f - 0.01f * Mathf.Clamp(now - s.EstimateTime, 0f, 1f);
            s.Kg = Mathf.Max(s.Kg * decay, s.MaxKg * 0.9f);
            s.Kq = Mathf.Max(s.Kq * decay, s.MaxKq * 0.9f);
            s.EstimateTime = now;
            if (aircraft.gForce > 2.5f && worst > 0.05f)
            {
                float v = Mathf.Max(aircraft.speed, SpeedRef);
                float kg = worst / aircraft.gForce, kq = kg / (v * v);
                s.Kg = Mathf.Max(s.Kg, kg);
                s.Kq = Mathf.Max(s.Kq, kq);
                s.MaxKg = Mathf.Max(s.MaxKg, kg);
                s.MaxKq = Mathf.Max(s.MaxKq, kq);
                if (!s.Logged)
                {
                    s.Logged = true;
                    float b800 = s.BreakAt(800f / 3.6f), b1000 = s.BreakAt(1000f / 3.6f);
                    Plugin.Log.LogInfo($"Structure {Name(aircraft)}: joints at {worst:P0} of break load at {aircraft.gForce:0.0} g, {aircraft.speed * 3.6f:0} km/h; " +
                                       $"break estimated near {b800:0.0} g at 800 km/h and {b1000:0.0} g at 1000 km/h; limits {b800 * StructureMargin:0.0} g and {Mathf.Max(MinG, b1000 * StructureMargin):0.0} g.");
                }
            }
            return s;
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
