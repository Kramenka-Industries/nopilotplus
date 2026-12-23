using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// The mission editor's unit groups as runtime flights. A group of aircraft (two or more, not detached) is a
    /// flight: the group's leader is the lead, the rest get slots numbered by persistent ID so every aircraft agrees
    /// on who is where without any communication. Slot geometry comes from the group's formation shape and spacing
    /// (the stock game never gives aircraft formation offsets at runtime), with a finger-four/echelon fallback.
    /// The flight holds formation on the way in until the fight starts (a hostile close, a missile in the air, a
    /// member already fighting, the lead lost), then breaks: for three seconds each wingman flies a split heading
    /// with its slot's side so the flight fans out instead of everyone turning into their neighbour.
    /// </summary>
    internal static class Flight
    {
        private const float RefreshInterval = 2f;
        private const float BreakCheckInterval = 0.25f;
        private const float SplitSeconds = 3f;

        internal sealed class Group
        {
            public UnitGroup Source;
            public Aircraft Lead;
            public readonly List<Aircraft> Members = new List<Aircraft>();
            public readonly Dictionary<Aircraft, int> Slot = new Dictionary<Aircraft, int>();
            public int Count => Members.Count;
            public float NextRefresh;
            public float NextBreakCheck;
            public bool Holding;
            public float BrokeAt = -1f;
            public float HeldSince;
            public Vector3 BreakHeading;
        }

        private static readonly Dictionary<UnitGroup, Group> Groups = new Dictionary<UnitGroup, Group>();
        private static readonly Dictionary<Aircraft, UnitGroup> GroupOf = new Dictionary<Aircraft, UnitGroup>();

        internal static int Breaks;

        internal static void Reset()
        {
            Groups.Clear();
            GroupOf.Clear();
            Breaks = 0;
        }

        // ---- group lookup ---------------------------------------------------------------------------

        /// <summary>The flight group this aircraft belongs to (refreshing membership as it ages), or null.</summary>
        internal static Group GroupFor(Aircraft a)
        {
            if (a == null || !a.TryGetUnitGroup(out var source) || source == null) return null;
            if (source.unitGroupType != UnitGroupType.Aircraft) return null;
            float now = Time.time;
            if (!Groups.TryGetValue(source, out var g) || now >= g.NextRefresh)
                g = Refresh(source, g, now);
            if (g == null || g.Count < 2 || g.Lead == null) return null;
            return g;
        }

        private static void Prune()
        {
            List<UnitGroup> dead = null;
            foreach (var key in Groups.Keys)
            {
                if (key != null) continue;
                dead ??= new List<UnitGroup>();
                dead.Add(key);
            }
            if (dead != null)
                foreach (var key in dead) Groups.Remove(key);
        }

        private static Group Refresh(UnitGroup source, Group g, float now)
        {
            if (g == null)
            {
                if (Groups.Count > 64) Prune();
                g = new Group { Source = source, HeldSince = now };
                Groups[source] = g;
            }
            g.NextRefresh = now + RefreshInterval;
            g.Members.Clear();
            g.Slot.Clear();
            var aircraft = new List<Aircraft>();
            try
            {
                foreach (var kv in source.members)
                {
                    var member = kv.Value;
                    if (member.detached) continue;
                    if (member.unit is Aircraft ac && !ac.disabled && ac.IsServer) aircraft.Add(ac);
                }
            }
            catch { /* membership changed under us */ }
            Aircraft lead = null;
            try { source.TryGetLeader(out Unit leader); lead = leader as Aircraft; }
            catch { lead = null; }
            if (lead == null || lead.disabled || !aircraft.Contains(lead))
            {
                // No leader in the group (lost or not attached): the first member by ID takes over.
                lead = null;
                uint best = uint.MaxValue;
                foreach (var ac in aircraft)
                    if (ac.persistentID.Id < best) { best = ac.persistentID.Id; lead = ac; }
            }
            if (lead != null)
            {
                aircraft.Remove(lead);
                aircraft.Sort((x, y) => x.persistentID.Id.CompareTo(y.persistentID.Id));
                g.Members.Add(lead);
                g.Slot[lead] = 0;
                foreach (var ac in aircraft)
                {
                    g.Slot[ac] = g.Members.Count;
                    g.Members.Add(ac);
                }
                g.Lead = lead;
            }
            else
            {
                g.Lead = null;
            }
            foreach (var ac in g.Members) GroupOf[ac] = source;
            return g;
        }

        internal static bool IsLead(Aircraft a)
        {
            var g = GroupFor(a);
            return g != null && g.Lead == a;
        }

        /// <summary>The other aircraft of the flight.</summary>
        internal static List<Aircraft> Mates(Aircraft a)
        {
            var list = new List<Aircraft>();
            MatesInto(a, list);
            return list;
        }

        /// <summary>Fills an existing list with the other aircraft of the flight (no per-call allocation).</summary>
        internal static int MatesInto(Aircraft a, List<Aircraft> into)
        {
            into.Clear();
            var g = GroupFor(a);
            if (g == null) return 0;
            for (int i = 0; i < g.Members.Count; i++)
            {
                var m = g.Members[i];
                if (m != a && m != null && !m.disabled) into.Add(m);
            }
            return into.Count;
        }

        internal static bool SameFlight(Aircraft a, Aircraft b)
        {
            if (a == null || b == null || a == b) return false;
            var g = GroupFor(a);
            return g != null && g.Slot.ContainsKey(b);
        }

        // ---- slots ----------------------------------------------------------------------------------

        /// <summary>Slot offset (right, up, back) in metres relative to the lead's flat track.</summary>
        internal static Vector3 Offset(Group g, int slot)
        {
            if (slot <= 0) return Vector3.zero;
            float s = Settings.FormationSpacing.Value;
            float raw = 0f;
            FormationShape shape = FormationShape.None;
            try
            {
                var f = g.Source.Formation;
                if (f != null) { shape = f.formationShape; raw = f.formationSpacing; }
            }
            catch { /* formation data optional */ }
            if (raw >= 30f) s = Mathf.Clamp(raw, 30f, 400f);
            if (g.Source.looseFormation) s *= 1.6f;
            const float stepDown = 25f;
            switch (shape)
            {
                case FormationShape.Offensive: // line abreast
                {
                    int rank = (slot + 1) / 2;
                    float side = slot % 2 == 1 ? 1f : -1f;
                    return new Vector3(side * 1.4f * s * rank, 0f, 0f);
                }
                case FormationShape.Box:
                    return slot switch
                    {
                        1 => new Vector3(s, 0f, 0f),
                        2 => new Vector3(0f, -stepDown, 1.3f * s),
                        3 => new Vector3(s, -stepDown, 1.3f * s),
                        _ => new Vector3(s * (slot - 2), 0f, 1.3f * s * (slot - 1)),
                    };
                case FormationShape.Column: // trail
                    return new Vector3(0f, -stepDown * slot, 1.3f * s * slot);
                case FormationShape.Defensive: // wide echelon
                    return new Vector3(s * slot, -stepDown * 0.5f * slot, 0.6f * s * slot);
                default:
                    return Count(g.Count, slot, s);
            }
        }

        private static Vector3 Count(int count, int slot, float s)
        {
            if (count <= 2) return new Vector3(s * slot, 0f, 0.6f * s * slot); // echelon
            if (count == 3) // vic: #2 left, #3 right
            {
                float side = slot % 2 == 1 ? -1f : 1f;
                int rank = (slot + 1) / 2;
                return new Vector3(side * s * rank, 0f, 0.7f * s * rank);
            }
            // Finger four: #2 left, #3 right, the rest trailing on the right.
            switch (slot)
            {
                case 1: return new Vector3(-s, 0f, 0.6f * s);
                case 2: return new Vector3(1.2f * s, 0f, 0.6f * s);
                default: return new Vector3((1.2f + slot - 2) * s, 0f, 0.6f * s * (slot - 1));
            }
        }

        /// <summary>The lead and slot offset of a wingman holding formation; false otherwise.</summary>
        internal static bool TryGetSlot(Aircraft a, out Aircraft leader, out Vector3 offset)
        {
            leader = null;
            offset = Vector3.zero;
            var g = GroupFor(a);
            if (g == null || !g.Holding || g.Lead == null || g.Lead == a) return false;
            if (!g.Slot.TryGetValue(a, out int slot) || slot <= 0) return false;
            leader = g.Lead;
            offset = Offset(g, slot);
            return true;
        }

        // ---- holding and breaking -------------------------------------------------------------------

        internal static bool Holding(Aircraft a)
        {
            var g = GroupFor(a);
            return g != null && g.Holding;
        }

        /// <summary>The 3 s split after a break: 30 deg off the lead's heading to the slot's side, stacking by slot.</summary>
        internal static bool TryGetSplit(Aircraft a, out Vector3 direction)
        {
            direction = Vector3.zero;
            var g = GroupFor(a);
            if (g == null || g.BrokeAt < 0f || Time.time - g.BrokeAt > SplitSeconds) return false;
            if (g.Lead == a || !g.Slot.TryGetValue(a, out int slot) || slot <= 0) return false;
            Vector3 slotOffset = Offset(g, slot);
            float side = Mathf.Abs(slotOffset.x) > 1f ? Mathf.Sign(slotOffset.x) : (slot % 2 == 0 ? 1f : -1f);
            float vertical = slotOffset.y < -1f ? -0.12f : 0.06f * (slot % 2 == 0 ? 1f : -1f);
            direction = (Quaternion.AngleAxis(30f * side, Vector3.up) * g.BreakHeading + Vector3.up * vertical).normalized;
            return true;
        }

        /// <summary>Per physics step from the FilterInputs postfix: starts and ends formation holding.</summary>
        internal static void Tick(Aircraft a)
        {
            if (a == null) return;
            var g = GroupFor(a);
            if (g == null) return;
            float now = Time.time;
            if (now < g.NextBreakCheck) return;
            g.NextBreakCheck = now + BreakCheckInterval;
            try { CheckBreak(g, now); }
            catch { /* keep state */ }
        }

        private static void CheckBreak(Group g, float now)
        {
            string reason = null;
            if (g.Lead == null || g.Lead.disabled || g.Lead.Player != null || !g.Lead.IsServer) reason = "lead lost";
            else if (!g.Holding)
            {
                // Hold formation on the way in unless someone is already fighting.
                if (Fight.Flying(g.Lead) || Defence.Flying(g.Lead) || Retreat.IsRetreating(g.Lead)) return;
                g.Holding = true;
                g.HeldSince = now;
                g.BrokeAt = -1f;
                Plugin.Log.LogInfo($"{Name(g.Lead)}: flight of {g.Count} holding formation.");
                return;
            }
            else
            {
                float breakRange = Settings.FormationBreakRange.Value;
                Vector3 leadPos = g.Lead.transform.position;
                foreach (var ac in g.Members)
                {
                    if (ac == null || ac.disabled) { reason = "member lost"; break; }
                    var mw = ac.GetMissileWarningSystem();
                    if (mw != null && mw.IsWarning()) { reason = "missile inbound"; break; }
                    if (Fight.Flying(ac) || Defence.Flying(ac) || Retreat.IsRetreating(ac)) { reason = "member engaged"; break; }
                    // A target assigned (by the stock AI or the commander): the flight stops parading and goes to work.
                    if (Api.CombatTarget(Api.CombatState(ac)) != null) { reason = "target assigned"; break; }
                    if (Threat.NearestHostile(ac, breakRange, 180f, out float d, out _) != null && d < breakRange)
                    {
                        // Only a hostile actually coming for the flight breaks it: one closing or pointing at a member.
                        if (HostileComingFor(ac, breakRange)) { reason = "in range"; break; }
                    }
                }
                if (reason == null && now - g.HeldSince > Settings.FormationMaxHold.Value) reason = "held too long";
            }
            if (reason == null) return;
            g.Holding = false;
            g.BrokeAt = now;
            g.BreakHeading = FlatForward(g.Lead, g.Lead.transform.forward);
            Breaks++;
            Plugin.Log.LogInfo($"{Name(g.Lead)}: broke formation ({reason}).");
        }

        /// <summary>A hostile inside <paramref name="range"/> pointing at the aircraft or closing on it.</summary>
        private static bool HostileComingFor(Aircraft a, float range)
        {
            if (a.NetworkHQ == null) return false;
            Vector3 pos = a.transform.position;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ == null || h.NetworkHQ == a.NetworkHQ) continue;
                Vector3 rel = pos - h.transform.position;
                float d = rel.magnitude;
                if (d >= range || d < 1f) continue;
                Vector3 hv = h.rb != null ? h.rb.linearVelocity : Vector3.zero;
                Vector3 av = a.rb != null ? a.rb.linearVelocity : Vector3.zero;
                float closing = Vector3.Dot(hv - av, -rel / d);
                if (Vector3.Angle(h.transform.forward, -rel) < 40f || closing > 80f) return true;
            }
            return false;
        }

        internal static Vector3 FlatForward(Aircraft a, Vector3 fallback)
        {
            Vector3 v = a != null && a.rb != null ? a.rb.linearVelocity : Vector3.zero;
            v.y = 0f;
            if (v.sqrMagnitude > 100f) return v.normalized;
            if (a != null)
            {
                Vector3 f = a.transform.forward;
                f.y = 0f;
                if (f.sqrMagnitude > 1e-3f) return f.normalized;
            }
            fallback.y = 0f;
            return fallback.sqrMagnitude > 1e-3f ? fallback.normalized : Vector3.forward;
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
