using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Air-to-air shooting outside the stock AI's attack modes:
    /// - Riposte: an opportunistic shot at any moment a hostile aircraft is on the nose (during a manoeuvre, a
    ///   defensive turn, a recovery or just flying), one air-to-air missile or a gun burst, with a friendly
    ///   line-of-fire check.
    /// - Guns on target: the hunt's own lead-corrected gun burst and snap missile inside close range.
    /// - Over-the-shoulder shot: a radar-guided missile fired back at a pursuer behind while extending or
    ///   retreating (an infrared seeker cannot see behind).
    /// All shots go through WeaponManager (the same release paths the stock AI uses) and the station's own
    /// readiness/rate limit. While the mod flies the aircraft (hunt, crank, post-stall, retreat) the stock AI's
    /// own missile and gun firing is suppressed so a shot is not taken twice or outside the chosen tactic.
    /// </summary>
    internal static class Shots
    {
        private const float GunRange = 1500f;      // m
        private const float GunCone = 3f;          // deg, gunsight alignment for a riposte burst
        private const float FriendlyCone = 6f;     // deg

        private static readonly Dictionary<Aircraft, float> NextRiposte = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextRiposteScan = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextParthian = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextSnap = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextGuns = new Dictionary<Aircraft, float>();

        internal static int Ripostes, Parthians, SnapShots, GunBursts;

        internal static void Reset()
        {
            NextRiposte.Clear();
            NextRiposteScan.Clear();
            NextParthian.Clear();
            NextSnap.Clear();
            NextGuns.Clear();
        }

        internal static void Apply(Harmony harmony)
        {
            // While the mod's controller flies an aircraft, the stock attack modes do not fire for it.
            Plugin.Patch("fight: own missile fire",
                AccessTools.Method(typeof(AIPilotCombatModes), "UseMissiles"),
                prefix: nameof(SuppressStockFirePrefix), owner: typeof(Shots));
            Plugin.Patch("fight: own gun fire",
                AccessTools.Method(typeof(AIPilotCombatModes), "UseFixedGuns"),
                prefix: nameof(SuppressStockFirePrefix), owner: typeof(Shots));
        }

        private static bool SuppressStockFirePrefix(AIPilotCombatModes __instance)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (a == null || !Settings.Enabled.Value || !Settings.Fight.Value) return true;
                if (!Api.IsAi(a)) return true;
                return !(Fight.Flying(a) || Retreat.IsRetreating(a));
            }
            catch { return true; }
        }

        // ---- station selection -----------------------------------------------------------------------

        /// <summary>
        /// A loaded air-to-air missile station that can be fired at <paramref name="target"/> at
        /// <paramref name="dist"/>: range between the stock minimum (at least 400 m) and
        /// <paramref name="rangeShare"/> of the maximum, the station ready.
        /// </summary>
        internal static WeaponStation AamStation(Aircraft a, float dist, float rangeShare, float maxDist, out WeaponInfo chosen)
        {
            chosen = null;
            if (a?.weaponStations == null) return null;
            WeaponStation best = null;
            float bestRange = -1f;
            var current = a.weaponManager != null ? a.weaponManager.currentWeaponStation : null;
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo || s.Ammo <= 0 || s.Reloading || s.SalvoInProgress) continue;
                if (!Threat.IsAirToAirMissile(info)) continue;
                var req = info.targetRequirements;
                if (!s.Ready()) continue;
                if (dist < Mathf.Max(req.minRange, 400f) || dist > req.maxRange * rangeShare) continue;
                if (maxDist > 0f && dist > maxDist) continue;
                float score = (s == current ? 1000f : 0f) + req.maxRange;
                if (score > bestRange)
                {
                    bestRange = score;
                    best = s;
                    chosen = info;
                }
            }
            return best;
        }

        internal static bool FireAt(Aircraft a, WeaponStation station, Unit target)
        {
            var wm = a?.weaponManager;
            if (wm == null || station == null || target == null) return false;
            try
            {
                wm.ClearTargetList();
                wm.AddTargetList(target);
                if (wm.currentWeaponStation != station) wm.SetActiveStation(station.Number);
                wm.Fire();
                return true;
            }
            catch { return false; }
        }

        private static float SkillCone(Aircraft a)
        {
            float s = Api.Skill(a);
            return s >= 1.2f ? 16f : s >= 1.0f ? 12f : 8f;
        }

        private static float SkillRiposteGap(Aircraft a)
        {
            float s = Api.Skill(a);
            return s >= 1.2f ? 2.5f : s >= 1.0f ? 4f : 6f;
        }

        // ---- riposte ----------------------------------------------------------------------------------

        /// <summary>Called every physics step: an opportunistic missile or gun burst at a hostile on the nose.</summary>
        internal static void Riposte(Aircraft a)
        {
            if (a == null || a.disabled || !Api.Skilled(a) || a.NetworkHQ == null) return;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a) || Api.OnGround(a)) return;
            if (Retreat.IsRetreating(a)) return;
            if (Fight.IsPursuing(a)) return; // the hunt does its own shooting
            float now = Time.time;
            if (NextRiposte.TryGetValue(a, out float next) && now < next) return;
            // Look around for a target at 5 Hz, not every physics step (this scans the aircraft list).
            if (NextRiposteScan.TryGetValue(a, out float scanAt) && now < scanAt) return;
            NextRiposteScan[a] = now + 0.2f;

            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            Aircraft best = null;
            float bestOff = 999f, bestDist = 0f;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                Vector3 rel = h.transform.position - pos;
                float off = Vector3.Angle(fwd, rel);
                if (off < bestOff) { best = h; bestOff = off; bestDist = rel.magnitude; }
            }
            if (best == null || bestOff > SkillCone(a) || Threat.FriendlyInLine(a, fwd, bestDist)) return;

            if (bestDist <= GunRange && bestOff <= GunCone)
            {
                if (now >= GunTime(a))
                {
                    NextGuns[a] = now + 0.6f;
                    try { a.weaponManager?.FireGuns(); } catch { /* no guns */ }
                }
                return;
            }

            // A tasked aircraft on a ground task keeps its air-to-air missiles for self-defence only.
            bool groundTask = Interop.IsTasked(a) && !(Api.CombatTarget(Api.CombatState(a)) is Aircraft);
            var station = AamStation(a, bestDist, 0.7f, groundTask ? 2500f : 5000f, out var info);
            if (station == null) return;
            if (FireAt(a, station, best))
            {
                Ripostes++;
                NextRiposte[a] = now + SkillRiposteGap(a);
                string doing = Fight.Describe(a);
                Plugin.Log.LogInfo($"{Name(a)}: riposte during {doing}, {info.weaponName} at {bestDist:0} m, {bestOff:0.0} deg off the nose.");
            }
            else NextRiposte[a] = now + 4f;
        }

        private static float GunTime(Aircraft a) => NextGuns.TryGetValue(a, out float t) ? t : 0f;

        // ---- hunting shots ---------------------------------------------------------------------------

        /// <summary>
        /// The hunt's own guns and snap missile: a gun burst when the lead-corrected nose is within 10 deg of the
        /// target inside 1.5 km (and 3 deg inside 1 km), else one missile when the target is inside 3 km and 16 deg
        /// of the nose. Returns true if anything was fired.
        /// </summary>
        internal static bool OnTarget(Aircraft a, Aircraft target, Vector3 fwd, Vector3 lookDir, float dist, float off, ref float bestAim)
        {
            if (target == null || target.disabled) return false;
            if (off < bestAim) bestAim = off;
            if (off > 10f || Threat.FriendlyInLine(a, fwd, dist)) return false;
            float now = Time.time;
            var profile = Settings.AirframeProfiles.Value ? Profiles.For(a) : null;
            bool hasGun = profile == null || profile.Guns > 0;
            if (hasGun && dist <= GunRange && (off <= 3f || (dist <= 1000f && off <= 6f)))
            {
                if (now >= GunTime(a))
                {
                    NextGuns[a] = now + 0.35f;
                    try { a.weaponManager?.FireGuns(); GunBursts++; } catch { /* no guns */ }
                    return true;
                }
            }
            if (dist <= 3000f && off <= 16f && now >= SnapTime(a))
            {
                var station = AamStation(a, dist, 0.85f, 3000f, out var info);
                if (station != null && FireAt(a, station, target))
                {
                    SnapShots++;
                    NextSnap[a] = now + 2.5f;
                    Plugin.Log.LogInfo($"{Name(a)}: snap shot, {info.weaponName} at {dist:0} m, {off:0.0} deg off the nose.");
                    return true;
                }
            }
            return false;
        }

        private static float SnapTime(Aircraft a) => NextSnap.TryGetValue(a, out float t) ? t : 0f;

        // ---- over-the-shoulder ----------------------------------------------------------------------

        /// <summary>
        /// A radar-guided missile fired back at a pursuer behind (rear hemisphere, 1.5 km to half the missile's
        /// range, not falling away), one every 8 s.
        /// </summary>
        internal static bool Parthian(Aircraft a, Aircraft pursuer)
        {
            if (!Settings.ParthianShots.Value || a == null || a.disabled || pursuer == null || pursuer.disabled || a.weaponStations == null) return false;
            float now = Time.time;
            if (NextParthian.TryGetValue(a, out float next) && now < next) return false;
            Vector3 rel = pursuer.transform.position - a.transform.position;
            float dist = rel.magnitude;
            if (Vector3.Angle(a.transform.forward, rel) < 100f) return false; // not behind
            Vector3 pv = pursuer.rb != null ? pursuer.rb.linearVelocity : Vector3.zero;
            float closing = -Vector3.Dot(pv - Api.Velocity(a), rel / Mathf.Max(dist, 1f));
            if (closing < -30f) return false; // falling away: not worth a missile
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo || s.Ammo <= 0 || !s.Ready()) continue;
                if (!Threat.IsAirToAirMissile(info) || !Threat.IsRadarMissile(info)) continue; // radar seekers only
                if (dist < 1500f || dist > info.targetRequirements.maxRange * 0.5f) continue;
                if (FireAt(a, s, pursuer))
                {
                    Parthians++;
                    NextParthian[a] = now + 8f;
                    Plugin.Log.LogInfo($"{Name(a)}: over-the-shoulder shot, {info.weaponName} at a pursuer {dist:0} m behind, closing {closing:0} m/s.");
                    return true;
                }
                NextParthian[a] = now + 8f;
                return false;
            }
            return false;
        }

        internal static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
