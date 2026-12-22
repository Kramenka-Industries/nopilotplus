using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Wingmen deciding for themselves, once the flight has broken formation, whether to stay on the lead's fight or
    /// peel off after someone else:
    /// - a hostile pointing at a flight mate from close behind (the most urgent);
    /// - an unescorted support aircraft (no air-to-air weapons at all: radar plane, transport, tanker) within reach.
    /// At most half the wingmen go (rounded down: a two-ship stays together), the lead never leaves its own fight,
    /// a lead in trouble calls the others back, and a wingman rejoins once its target is down, far off, or after a
    /// while. Bravery and skill decide how readily a wingman goes. The wingman's target steers the mod's hunt; the
    /// stock AI's own target choice is left alone for pilots the mod does not fly.
    /// </summary>
    internal static class Wingmen
    {
        private const float Interval = 3f;
        private const float MaxRange = 20000f;     // m from the wingman to a split target
        private const float LeashRange = 30000f;   // m: a split target this far off is given up
        private const float MaxSplitSeconds = 75f;
        private const float RethinkAfter = 12f;

        private sealed class Detach
        {
            public Aircraft Target;
            public float Since;
            public string Why;
        }

        private static readonly Dictionary<Aircraft, Detach> Detached = new Dictionary<Aircraft, Detach>();
        private static readonly Dictionary<Aircraft, float> RejoinedAt = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextLook = new Dictionary<Aircraft, float>();
        private static readonly Dictionary<Aircraft, float> NextCoverGunLog = new Dictionary<Aircraft, float>();

        internal static int Splits, Rejoins;

        internal static void Reset()
        {
            Detached.Clear();
            RejoinedAt.Clear();
            NextLook.Clear();
            NextCoverGunLog.Clear();
            Splits = 0;
            Rejoins = 0;
        }

        /// <summary>The target a detached wingman has taken on, if any.</summary>
        internal static bool TryGetTarget(Aircraft a, out Aircraft target)
        {
            target = null;
            if (a == null || !Detached.TryGetValue(a, out var d)) return false;
            if (d.Target == null || d.Target.disabled) return false;
            target = d.Target;
            return true;
        }

        internal static bool IsDetached(Aircraft a) => a != null && Detached.ContainsKey(a);

        /// <summary>Per physics step from the FilterInputs postfix for each AI aircraft in a flight.</summary>
        internal static void Tick(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.Wingmen.Value) return;
            var g = Flight.GroupFor(a);
            if (g == null || g.Holding || g.Lead == null || g.Lead.disabled) { Detached.Remove(a); return; }
            float now = Time.time;
            if (NextLook.TryGetValue(a, out float next) && now < next) return;
            NextLook[a] = now + Interval;
            if (a == g.Lead) return; // the lead fights its own fight
            if (!Api.Skilled(a) || Retreat.IsRetreating(a)) { Detached.Remove(a); return; }
            Look(a, g, now);
        }

        private static void Look(Aircraft a, Flight.Group g, float now)
        {
            float eager = Mathf.Lerp(0.35f, 0.85f, Api.Bravery(a));
            bool leadBusy = g.Lead != null && Fight.Flying(g.Lead);

            // Rejoin?
            if (Detached.TryGetValue(a, out var d))
            {
                string back = d.Target == null || d.Target.disabled ? "target down"
                    : (d.Target.transform.position - a.transform.position).magnitude > LeashRange ? "target too far"
                    : now - d.Since > MaxSplitSeconds ? "been away long enough"
                    : InTrouble(g.Lead, out _) ? "lead needs help"
                    : null;
                if (back != null)
                {
                    Detached.Remove(a);
                    RejoinedAt[a] = now;
                    Rejoins++;
                    Plugin.Log.LogInfo($"{Name(a)}: rejoining {Name(g.Lead)}'s flight ({back}).");
                }
                else return; // stay on the target
            }
            if (RejoinedAt.TryGetValue(a, out float rejoined) && now - rejoined < RethinkAfter) return;

            // At most half the flight may be away from the lead.
            int allowed = (g.Count - 1) / 2;
            if (allowed <= 0) return; // a two-ship stays together
            int away = 0;
            foreach (var m in g.Members)
                if (m != g.Lead && Detached.ContainsKey(m)) away++;
            if (away >= allowed) return;

            // 1. Cover: a hostile on a mate's tail. The most urgent hostile backed by the boldest pilots.
            float best = 0f;
            Aircraft pick = null;
            string why = null;
            foreach (var mate in g.Members)
            {
                if (mate == null || mate.disabled || mate == a) continue;
                if (!InTrouble(mate, out Aircraft attacker)) continue;
                if (attacker == a || attacker.NetworkHQ == a.NetworkHQ) continue;
                float dist = Vector3.Distance(attacker.transform.position, a.transform.position);
                if (dist > MaxRange * 0.6f) continue;
                float score = 1f - dist / (MaxRange * 0.6f);
                if (score > best && eager >= 0.4f)
                {
                    best = score;
                    pick = attacker;
                    why = $"covering {Name(mate)}: {Name(attacker)} on its tail, {dist:0} m from us";
                }
            }
            // 2. A support aircraft (no air-to-air teeth) nobody is on yet.
            if (pick == null && eager >= 0.6f && leadBusy)
            {
                foreach (var h in UnitRegistry.allAircraft)
                {
                    if (h == null || h.disabled || h == a || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                    if (!IsSupport(h)) continue;
                    float dist = Vector3.Distance(h.transform.position, a.transform.position);
                    if (dist > MaxRange) continue;
                    bool taken = false;
                    foreach (var m in g.Members)
                    {
                        if (m == null) continue;
                        if (Fight.IsTargeting(m, h) || (Detached.TryGetValue(m, out var od) && od.Target == h)) { taken = true; break; }
                    }
                    if (taken) continue;
                    float score = 1f - dist / MaxRange;
                    if (score > best)
                    {
                        best = score;
                        pick = h;
                        why = $"peeling off after {Name(h)} (no air-to-air weapons), {dist:0} m";
                    }
                }
            }
            if (pick == null) return;

            Detached[a] = new Detach { Target = pick, Since = now, Why = why };
            Splits++;
            Plugin.Log.LogInfo($"{Name(a)}: splitting from {Name(g.Lead)}: {why}.");
        }

        /// <summary>A hostile behind the aircraft inside 2.5 km and pointing at it.</summary>
        private static bool InTrouble(Aircraft victim, out Aircraft attacker)
        {
            attacker = null;
            if (victim == null || victim.disabled || victim.NetworkHQ == null) return false;
            Vector3 pos = victim.transform.position;
            float best = 2500f;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == victim || h.disabled || h.NetworkHQ == null || h.NetworkHQ == victim.NetworkHQ) continue;
                Vector3 rel = h.transform.position - pos;
                float d = rel.magnitude;
                if (d >= best) continue;
                if (Vector3.Angle(victim.transform.forward, rel) < 100f) continue; // must be behind the victim
                if (Vector3.Angle(h.transform.forward, -rel) > 30f) continue;       // and pointing at it
                attacker = h;
                best = d;
            }
            return attacker != null;
        }

        /// <summary>No air-to-air weapons at all: radar planes, transports, tankers, bombers that cannot fight back.</summary>
        internal static bool IsSupport(Aircraft h)
        {
            if (h?.weaponStations == null) return false;
            bool anyWeapon = false;
            for (int i = 0; i < h.weaponStations.Count; i++)
            {
                var s = h.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo) continue;
                anyWeapon = true;
                if (info.gun || Threat.IsAirToAirMissile(info)) return false;
            }
            return anyWeapon || h.weaponStations.Count == 0;
        }

        private static string Name(Unit u)
        {
            if (u == null) return "unknown";
            if (u.definition != null && !string.IsNullOrEmpty(u.definition.unitName)) return u.definition.unitName;
            return u.name;
        }
    }
}
