using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Threat sensing for the defence: incoming missiles (seeker type, launcher, time to impact), hostile aircraft
    /// pointing at us from behind (for gun defence), and the terrain queries masking and ridge bait need.
    /// </summary>
    internal static class Threat
    {
        /// <summary>Nearest missile tracking this aircraft: position, distance, closing speed and time to impact.</summary>
        internal static bool Inbound(Aircraft a, out Missile missile, out float dist, out float impact, out float closing)
        {
            missile = null;
            dist = 0f;
            impact = 0f;
            closing = 0f;
            if (a == null || a.rb == null) return false;
            try
            {
                var mw = a.GetMissileWarningSystem();
                if (mw == null || !mw.TryGetNearestIncoming(out missile) || missile == null || missile.disabled) return false;
                Vector3 rel = missile.transform.position - a.transform.position;
                dist = rel.magnitude;
                Vector3 mv = missile.rb != null ? missile.rb.linearVelocity : Vector3.zero;
                closing = -Vector3.Dot(mv - a.rb.linearVelocity, rel / Mathf.Max(dist, 1f));
                if (closing < 10f) { missile = null; return false; }
                impact = dist / closing;
                return true;
            }
            catch { missile = null; return false; }
        }

        /// <summary>Radar-guided (ARH/SARH/ARAD): flares do nothing against it, the notch and jamming do.</summary>
        internal static bool IsRadarGuided(Missile m)
        {
            try
            {
                string s = m != null ? m.GetSeekerType() : null;
                return !string.IsNullOrEmpty(s) && (s.IndexOf("ARH", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                    s.IndexOf("SARH", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                    s.IndexOf("radar", System.StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch { return false; }
        }

        internal static string SeekerType(Missile m)
        {
            try { return m != null ? m.GetSeekerType() ?? "" : ""; }
            catch { return ""; }
        }

        /// <summary>
        /// The nearest hostile aircraft behind this one and pointing at it (within <paramref name="cone"/> degrees of
        /// the attacker's nose), inside <paramref name="range"/>. Sourced from the side's tracking database.
        /// </summary>
        internal static Aircraft GunAttacker(Aircraft a, float range, float cone)
        {
            if (a == null || a.NetworkHQ == null) return null;
            Aircraft best = null;
            float bestDist = range;
            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            try
            {
                foreach (var pair in a.NetworkHQ.trackingDatabase)
                {
                    if (!pair.Value.TryGetUnit(out Unit unit)) continue;
                    if (!(unit is Aircraft h) || h == a || h.disabled || h.NetworkHQ == a.NetworkHQ) continue;
                    Vector3 rel = h.transform.position - pos;
                    float d = rel.magnitude;
                    if (d >= bestDist) continue;
                    if (Vector3.Angle(fwd, rel) < 100f) continue;                     // must be behind us
                    if (Vector3.Angle(h.transform.forward, -rel) > cone) continue;    // and pointing at us
                    best = h;
                    bestDist = d;
                }
            }
            catch { /* tracking db changed under us */ }
            return best;
        }

        /// <summary>The nearest hostile aircraft behind this one pointing at it, as a masking threat (behind, 6 km, 30 deg).</summary>
        internal static Aircraft Pursuer(Aircraft a, float range, float cone) => GunAttacker(a, range, cone);

        /// <summary>Nearest hostile aircraft ahead of the wing line (within <paramref name="maxOffNose"/> deg).</summary>
        internal static Aircraft NearestHostile(Aircraft a, float maxDist, float maxOffNose, out float dist, out float offNose)
        {
            Aircraft best = null;
            dist = float.MaxValue;
            offNose = 180f;
            if (a == null || a.NetworkHQ == null) return null;
            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                Vector3 rel = h.transform.position - pos;
                float d = rel.magnitude;
                if (d >= maxDist || d >= dist) continue;
                float off = Vector3.Angle(fwd, rel);
                if (off > maxOffNose) continue;
                best = h; dist = d; offNose = off;
            }
            return best;
        }

        /// <summary>Nearest hostile aircraft behind us (more than 90 deg off the nose) within range.</summary>
        internal static Aircraft NearestBehind(Aircraft a, float maxDist, out float dist, out float offNose)
        {
            Aircraft best = null;
            dist = float.MaxValue;
            offNose = 0f;
            if (a == null || a.NetworkHQ == null) return null;
            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                Vector3 rel = h.transform.position - pos;
                float d = rel.magnitude;
                if (d >= maxDist || d >= dist) continue;
                float off = Vector3.Angle(fwd, rel);
                if (off < 100f) continue;
                best = h; dist = d; offNose = off;
            }
            return best;
        }

        /// <summary>
        /// A hostile that is an immediate threat rather than a target of opportunity: pointing at us (within
        /// <paramref name="cone"/>) inside <paramref name="range"/>, or close behind (inside
        /// <paramref name="behindRange"/>). Used when the aircraft's own target is something else (a ground task).
        /// </summary>
        internal static Aircraft ImmediateThreat(Aircraft a, float range, float behindRange, out float dist, out float offNose)
        {
            Aircraft best = null;
            dist = float.MaxValue;
            offNose = 180f;
            if (a == null || a.NetworkHQ == null) return null;
            Vector3 pos = a.transform.position, fwd = a.transform.forward;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                Vector3 rel = h.transform.position - pos;
                float d = rel.magnitude;
                if (d >= dist || d < 1f) continue;
                float off = Vector3.Angle(fwd, rel);
                bool behind = off > 100f && d < behindRange;
                bool pointing = d < range && Vector3.Angle(h.transform.forward, -rel) < 35f;
                if (!behind && !pointing) continue;
                best = h;
                dist = d;
                offNose = off;
            }
            return best;
        }

        /// <summary>A friendly aircraft in the line of fire (within 6 deg of the nose and nearer than the target): hold fire.</summary>
        internal static bool FriendlyInLine(Aircraft a, Vector3 fwd, float targetDist)
        {
            if (a == null || a.NetworkHQ == null) return false;
            var all = UnitRegistry.allAircraft;
            Vector3 pos = a.transform.position;
            for (int i = 0; i < all.Count; i++)
            {
                var m = all[i];
                if (m == null || m == a || m.disabled || m.NetworkHQ != a.NetworkHQ) continue;
                Vector3 rel = m.transform.position - pos;
                if (rel.magnitude < targetDist + 200f && Vector3.Angle(fwd, rel) < 6f) return true;
            }
            return false;
        }

        private static readonly Dictionary<WeaponInfo, bool> RadarMissile = new Dictionary<WeaponInfo, bool>();

        /// <summary>
        /// Radar-guided air-to-air missile (ARH or SARH), from the seeker on the weapon's prefab: the game's own
        /// target requirements do not say (its ARH missiles carry no minimum radar return).
        /// </summary>
        internal static bool IsRadarMissile(WeaponInfo info)
        {
            if (info == null || !info.missile || info.weaponPrefab == null) return false;
            if (RadarMissile.TryGetValue(info, out bool radar)) return radar;
            try
            {
                radar = info.weaponPrefab.GetComponentInChildren<ARHSeeker>(true) != null ||
                        info.weaponPrefab.GetComponentInChildren<SARHSeeker>(true) != null;
            }
            catch { radar = info.targetRequirements.minRadar > 0f; }
            if (RadarMissile.Count > 128) RadarMissile.Clear();
            RadarMissile[info] = radar;
            return radar;
        }

        internal static bool IsAirToAirMissile(WeaponInfo info) =>
            info != null && info.missile && !info.bomb && !info.gun && info.effectiveness.antiAir >= 0.5f &&
            info.effectiveness.antiAir > info.effectiveness.antiSurface;

        /// <summary>Longest radar-guided air-to-air missile range the aircraft carries.</summary>
        internal static float LongestRadarAam(Aircraft a)
        {
            float range = 0f;
            if (a?.weaponStations == null) return 0f;
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                if (s?.WeaponInfo == null || s.Cargo || s.Ammo <= 0) continue;
                if (IsRadarMissile(s.WeaponInfo) && IsAirToAirMissile(s.WeaponInfo))
                    range = Mathf.Max(range, s.WeaponInfo.targetRequirements.maxRange);
            }
            return range;
        }

        // ---- terrain --------------------------------------------------------------------------------

        /// <summary>Ground height (local y) under a point, or NaN over the sea / nothing.</summary>
        internal static float GroundY(Vector3 p)
        {
            if (Physics.Linecast(new Vector3(p.x, p.y + 6000f, p.z), new Vector3(p.x, Datum.LocalSeaY - 50f, p.z), out var hit, PhysicsLayers.StaticsMask))
                return hit.point.y > Datum.LocalSeaY + 1f ? hit.point.y : float.NaN;
            return float.NaN;
        }

        /// <summary>True when terrain blocks the line between the two points (the hit well short of the far end).</summary>
        internal static bool Blocked(Vector3 from, Vector3 to) =>
            Physics.Linecast(from, to, out var hit, PhysicsLayers.StaticsMask) && (to - hit.point).sqrMagnitude > 150f * 150f;

        internal const float CoverHeight = 60f; // m above the ground to fly at while masking

        /// <summary>
        /// The nearest low point 2-6 km out, within 100 deg either side of the nose, where the terrain hides an
        /// aircraft flying 60 m up from the threat. Nearer and straighter ahead scores better.
        /// </summary>
        internal static bool TryFindCover(Aircraft a, Vector3 threatPos, out Vector3 point, out float dist)
        {
            point = Vector3.zero;
            dist = 0f;
            Vector3 pos = a.transform.position;
            Vector3 flat = a.transform.forward;
            flat.y = 0f;
            if (flat.sqrMagnitude < 0.01f) return false;
            flat.Normalize();
            float bestScore = float.MaxValue;
            for (int ang = -100; ang <= 100; ang += 20)
            {
                Vector3 dir = Quaternion.AngleAxis(ang, Vector3.up) * flat;
                for (int i = 0; i < 4; i++)
                {
                    float d = i == 0 ? 2000f : i == 1 ? 3000f : i == 2 ? 4500f : 6000f;
                    Vector3 p = pos + dir * d;
                    float g = GroundY(p);
                    if (float.IsNaN(g)) continue;
                    Vector3 spot = new Vector3(p.x, g + CoverHeight, p.z);
                    if (!Blocked(threatPos, spot)) continue;
                    float score = d + Mathf.Abs(ang) * 25f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        point = new Vector3(p.x, g, p.z);
                        dist = d;
                    }
                }
            }
            return bestScore < float.MaxValue;
        }

        /// <summary>
        /// Ridge ahead (1.2-4 km) that tops out 60-600 m above the aircraft inside the next 1.5 km: the distance to
        /// the face where it first reaches our height, and the crest height (local y).
        /// </summary>
        internal static bool TryFindRidge(Aircraft a, out float face, out float crest)
        {
            face = 0f;
            crest = 0f;
            Vector3 pos = a.transform.position;
            Vector3 dir = a.rb != null ? a.rb.linearVelocity : a.transform.forward;
            dir.y = 0f;
            if (dir.sqrMagnitude < 1f) return false;
            dir.Normalize();
            float alt = pos.y;
            for (float d = 600f; d <= 4000f; d += 100f)
            {
                float g = GroundY(pos + dir * d);
                if (float.IsNaN(g)) return false; // the sea ahead
                if (g < alt - 20f) continue;
                if (d < 1200f) return false;      // already too close to set it up
                face = d;
                crest = g;
                for (float e = d; e <= d + 1500f; e += 100f)
                {
                    float h = GroundY(pos + dir * e);
                    if (!float.IsNaN(h)) crest = Mathf.Max(crest, h);
                }
                float rise = crest - alt;
                return rise >= 60f && rise <= 600f;
            }
            return false;
        }
    }
}
