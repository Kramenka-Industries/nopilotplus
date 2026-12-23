using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Leaving the fight: an AI aircraft with no air-to-air missile and no gun (or under a tenth of its rounds), or
    /// with fuel below the configured share, runs for home instead of staying to be shot. The stock AI flies its
    /// landing state when it runs out; here it keeps going (the landing switch is held off) and flies away from the
    /// nearest hostile at full power, still firing over-the-shoulder radar missiles at a pursuer. Runs on the server
    /// only, through the same rate controller as the rest of the flight code.
    /// </summary>
    internal static class Retreat
    {
        private sealed class State
        {
            public float Since;
            public string Why;
        }

        private static readonly Dictionary<Aircraft, State> Gone = new Dictionary<Aircraft, State>();
        private static readonly Dictionary<Aircraft, float> NextCheck = new Dictionary<Aircraft, float>();

        internal static int Retreated;

        internal static void Reset()
        {
            Gone.Clear();
            NextCheck.Clear();
            Retreated = 0;
        }

        internal static bool IsRetreating(Aircraft a) => a != null && Gone.ContainsKey(a);

        internal static void Apply(Harmony harmony)
        {
            Plugin.Patch("retreat: no landing switch",
                AccessTools.Method(typeof(Pilot), nameof(Pilot.SwitchState)),
                prefix: nameof(SwitchStatePrefix), owner: typeof(Retreat));
        }

        /// <summary>An AI aircraft that has left the fight does not get switched into the landing state by the stock AI.</summary>
        private static bool SwitchStatePrefix(Pilot __instance, PilotBaseState state)
        {
            try
            {
                if (__instance == null || !(state is AIPilotLandingState)) return true;
                var a = __instance.aircraft;
                if (!Settings.Enabled.Value || a == null || Survey.IsSubject(a)) return true;
                if (IsRetreating(a)) return false;
                // A skilled station profile (CAP, sweep) with fuel and ammunition stays on station instead of landing.
                if (Settings.Missions.Value && MissionProfiles.KeepsStation(a)) return false;
                return true;
            }
            catch { return true; }
        }

        internal static void Tick(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.Retreat.Value) return;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || Api.OnGround(a)) { Gone.Remove(a); return; }
            try
            {
                if (!Gone.ContainsKey(a))
                {
                    if (!Api.IsCombatAi(a)) return;
                    float now = Time.time;
                    if (NextCheck.TryGetValue(a, out float next) && now < next) return;
                    NextCheck[a] = now + 1f;
                    if (!ShouldLeave(a, out string why)) return;
                    if (Gone.Count > 128) Api.Prune(Gone);
                    Gone[a] = new State { Since = now, Why = why };
                    Retreated++;
                    NextCheck.Remove(a);
                    Plugin.Log.LogInfo($"{Name(a)}: leaving the fight ({why}); running for home.");
                    return;
                }
                Steer(a);
            }
            catch
            {
                /* steering only */
            }
        }

        private static bool ShouldLeave(Aircraft a, out string why)
        {
            why = null;
            float fuel = 1f;
            try { fuel = a.GetFuelLevel(); } catch { /* no tanks */ }
            bool tasked = Interop.IsTasked(a);
            // A commander flight retires on the commander's order (task done, time up). We only step in on emergency
            // fuel so it never flames out in mid-mission; Winchester does not turn a tasked flight around.
            float fuelFloor = tasked ? Settings.RetreatFuel.Value * 0.5f : Settings.RetreatFuel.Value;
            if (fuel > 0f && fuel < fuelFloor)
            {
                why = $"fuel at {fuel:P0}";
                return true;
            }
            if (tasked) return false;
            if (Winchester(a))
            {
                why = "no air-to-air missiles and no gun";
                return true;
            }
            return false;
        }

        /// <summary>No air-to-air missile left, and no gun or under a tenth of its rounds.</summary>
        internal static bool Winchester(Aircraft a)
        {
            if (a?.weaponStations == null) return false;
            int missiles = 0, rounds = 0, fullRounds = 0;
            bool carriesAirToAir = false;
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo) continue;
                if (info.gun) { rounds += s.Ammo; fullRounds += s.FullAmmo; carriesAirToAir = true; }
                else if (Threat.IsAirToAirMissile(info)) { missiles += s.Ammo; carriesAirToAir = true; }
            }
            if (!carriesAirToAir) return false; // a bomber with no air-to-air weapons at all is not Winchester
            if (missiles > 0) return false;
            if (fullRounds > 0 && rounds > fullRounds * 0.1f) return false;
            return true;
        }

        /// <summary>Full throttle away from the nearest hostile, wings level, climbing to a safe height, shooting back.</summary>
        private static void Steer(Aircraft a)
        {
            Vector3 pos = a.transform.position;
            Vector3 fwd = a.transform.forward, up = a.transform.up;
            Aircraft threat = Threat.NearestHostile(a, 30000f, 180f, out _, out _);
            Vector3 away = threat != null ? pos - threat.transform.position : fwd;
            away.y = 0f;
            if (away.sqrMagnitude < 1f) away = Api.FlatOf(fwd, fwd);
            away.Normalize();
            float climb = a.radarAlt < 1200f ? 0.35f : a.radarAlt < 2500f ? 0.12f : 0.03f;
            Vector3 want = (away + Vector3.up * climb).normalized;
            Vector3 omega = Api.Turn(fwd, want, 1.2f, 1.2f) + Api.KeepUp(fwd, up, 1.5f);
            Controller.ApplyRates(a, omega, 1f, 1f);

            Aircraft pursuer = Threat.NearestBehind(a, 8000f, out _, out _);
            if (pursuer != null) Shots.Parthian(a, pursuer);
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
