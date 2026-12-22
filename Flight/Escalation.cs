using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Veteran growth over a mission: a server AI aircraft's skill and bravery rise steadily from the values it
    /// spawned with (mission editor skill/bravery times the faction multiplier), up to configurable caps. Stock
    /// skill only makes missile evasion react sooner and more accurately; bravery only makes the pilot press
    /// targets it would otherwise avoid. Aircraft the mission script changes (ModifyUnitOutcome) are re-based so
    /// the script stays in charge.
    /// </summary>
    internal static class Escalation
    {
        private sealed class State
        {
            public float BaseSkill, BaseBravery;
            public float AppliedSkill, AppliedBravery;
            public float NextCheck;
            public bool CappedLogged;
        }

        private static readonly Dictionary<Aircraft, State> States = new Dictionary<Aircraft, State>();

        internal static void Reset() => States.Clear();

        /// <summary>
        /// Updates one AI aircraft's skill and bravery from mission time. Cheap: a dictionary lookup and one time
        /// comparison per call; the arithmetic runs at most once a second per aircraft.
        /// </summary>
        internal static void Update(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.SkillEscalation.Value) return;
            if (!Api.IsAi(a)) return;
            float now = Time.time;
            if (!States.TryGetValue(a, out var state))
            {
                if (States.Count > 128) Api.Prune(States);
                state = new State
                {
                    BaseSkill = a.skill,
                    BaseBravery = a.bravery,
                    AppliedSkill = a.skill,
                    AppliedBravery = a.bravery,
                };
                States[a] = state;
                state.NextCheck = now;
            }
            if (now < state.NextCheck) return;
            state.NextCheck = now + 1f;

            // An external change (mission outcome, script) becomes the new starting point.
            if (Mathf.Abs(a.skill - state.AppliedSkill) > 0.0001f || Mathf.Abs(a.bravery - state.AppliedBravery) > 0.0001f)
            {
                state.BaseSkill = a.skill;
                state.BaseBravery = a.bravery;
                state.AppliedSkill = a.skill;
                state.AppliedBravery = a.bravery;
                state.CappedLogged = false;
            }

            float minutes = MissionMinutes();
            float skill = Grow(state.BaseSkill, Settings.SkillPerMinute.Value, minutes, Settings.SkillCap.Value);
            float bravery = Grow(state.BaseBravery, Settings.BraveryPerMinute.Value, minutes, Settings.BraveryCap.Value);
            if (Mathf.Approximately(skill, state.AppliedSkill) && Mathf.Approximately(bravery, state.AppliedBravery)) return;

            state.AppliedSkill = skill;
            state.AppliedBravery = bravery;
            a.skill = skill;
            a.bravery = bravery;

            if (!state.CappedLogged && skill >= Settings.SkillCap.Value && bravery >= Settings.BraveryCap.Value)
            {
                state.CappedLogged = true;
                string name = a.definition != null ? a.definition.unitName : a.name;
                Plugin.Log.LogInfo($"Veterancy: {name} reached the caps (skill {skill:0.00}, bravery {bravery:0.00}) at {minutes:0.0} min.");
            }
        }

        /// <summary>Base value plus the per-minute raise, never lowering a value the mission already set above the cap.</summary>
        private static float Grow(float baseValue, float perMinute, float minutes, float cap)
        {
            float raised = baseValue + Mathf.Max(0f, perMinute) * minutes;
            return Mathf.Min(Mathf.Max(baseValue, cap), raised);
        }

        private static float MissionMinutes()
        {
            try
            {
                var mm = NetworkSceneSingleton<MissionManager>.i;
                if (mm != null) return Mathf.Max(0f, mm.MissionTime) / 60f;
            }
            catch { /* no mission manager yet */ }
            return 0f;
        }
    }
}
