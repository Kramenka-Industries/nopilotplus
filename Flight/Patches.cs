using System;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Phase 1 hooks: flight control and airframe limits.
    /// - Aircraft.FilterInputs postfix: the mod's controller writes the surfaces (ground-rush pull-ups now).
    /// - ControlsFilter.FlyByWire.Filter prefix/postfix: cap AI load factors by the structure governor and let
    ///   skilled pilots use a little of the airframe's structural margin above the stock g limit.
    /// - AutopilotPlane.AutoAim prefix: full steering effort while above the airframe's energy floor.
    /// A mission load resets the per-aircraft caches.
    /// </summary>
    internal static class FlightPatches
    {
        private struct Saved
        {
            public bool Changed;
            public float G, Alpha;
        }

        internal static void Apply(Harmony harmony)
        {
            Plugin.Patch("flight control in FilterInputs",
                AccessTools.Method(typeof(Aircraft), nameof(Aircraft.FilterInputs)),
                postfix: nameof(FilterInputsPostfix), owner: typeof(FlightPatches));

            Plugin.Patch("structure cap and limiter lift",
                AccessTools.Method(typeof(ControlsFilter.FlyByWire), nameof(ControlsFilter.FlyByWire.Filter)),
                prefix: nameof(FlyByWirePrefix), postfix: nameof(FlyByWirePostfix), owner: typeof(FlightPatches));

            Plugin.Patch("energy-fighting steering effort",
                AccessTools.Method(typeof(AutopilotPlane), nameof(AutopilotPlane.AutoAim), new[]
                {
                    typeof(GlobalPosition), typeof(bool), typeof(bool), typeof(bool),
                    typeof(float), typeof(float), typeof(bool), typeof(float), typeof(Vector3),
                }),
                prefix: nameof(AutoAimPrefix), owner: typeof(FlightPatches));

            Plugin.Patch("formation: stock attack AI paused while holding",
                AccessTools.Method(typeof(AIPilotCombatModes), "RunAttackMode"),
                prefix: nameof(HoldAttackPrefix), owner: typeof(FlightPatches));
            Plugin.Patch("formation: stock combat mode choice paused while holding",
                AccessTools.Method(typeof(AIPilotCombatModes), "ChooseCombatMode"),
                prefix: nameof(HoldAttackPrefix), owner: typeof(FlightPatches));
            Plugin.Patch("reset flight state per mission",
                AccessTools.Method(typeof(MissionManager), nameof(MissionManager.SetMission)),
                postfix: nameof(SetMissionPostfix), owner: typeof(FlightPatches));
        }

        /// <summary>
        /// While the flight holds formation on the way in, the stock combat AI's attack decisions and shooting are
        /// skipped: the lead flies the calm ingress the wingmen can hold, instead of turning hard and firing early.
        /// The formation breaks on the first sign of the fight, and the stock AI resumes at once.
        /// </summary>
        private static bool HoldAttackPrefix(AIPilotCombatModes __instance)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (!(Settings.Enabled.Value && Settings.Formation.Value && a != null && Api.IsAi(a) && Formation.Holding(a))) return true;
                // Only the no-target cruise is skipped: with a target assigned the attack mode (and every postfix on
                // it, e.g. the commander's area clamp) runs as normal, and the formation breaks on assignment anyway.
                return Api.CombatTarget(__instance) != null;
            }
            catch { return true; }
        }

        private static void SetMissionPostfix()
        {
            Controller.Reset();
            Stress.Reset();
            Escalation.Reset();
            Flight.Reset();
            Formation.Reset();
            Wingmen.Reset();
            Salvo.Reset();
            Defence.Reset();
            Jamming.Reset();
            Fight.Reset();
            Retreat.Reset();
            Shots.Reset();
            Orders.Reset();
            MissionProfiles.Reset();
            Profiles.ResetCache();
            Diagnostics.Reset();
            Interop.Reset();
        }

        private static bool ConfigLooksLikeAi(Aircraft a) => Api.IsAi(a);

        private static void FilterInputsPostfix(Aircraft __instance)
        {
            if (!ConfigLooksLikeAi(__instance)) return;
            // One try/catch for the whole per-step pipeline: a fault in one module must not throw out of a Harmony
            // postfix every physics step for every aircraft (Harmony would log it every time, and the log is written
            // synchronously: that alone can stall the game). The warning is rate-limited per aircraft.
            try
            {
                long t0 = Diagnostics.Begin();
                Escalation.Update(__instance);
                Diagnostics.End("escalation", t0); t0 = Diagnostics.Begin();
                Salvo.Tick(__instance);
                Diagnostics.End("salvo", t0); t0 = Diagnostics.Begin();
                Retreat.Tick(__instance);
                Diagnostics.End("retreat", t0); t0 = Diagnostics.Begin();
                Flight.Tick(__instance);
                Wingmen.Tick(__instance);
                Diagnostics.End("team", t0); t0 = Diagnostics.Begin();
                if (Formation.Deconflict(__instance)) { Diagnostics.End("deconflict", t0); return; }
                Diagnostics.End("deconflict", t0); t0 = Diagnostics.Begin();
                if (Formation.Holding(__instance))
                {
                    if (Formation.FlyLead(__instance) || Formation.Split(__instance) || Formation.Fly(__instance))
                    {
                        Diagnostics.End("formation", t0);
                        return;
                    }
                }
                Diagnostics.End("formation", t0); t0 = Diagnostics.Begin();
                Defence.Tick(__instance);
                Diagnostics.End("defence", t0); t0 = Diagnostics.Begin();
                Fight.Tick(__instance);
                Diagnostics.End("fight", t0); t0 = Diagnostics.Begin();
                Controller.Hook(__instance);
                Diagnostics.End("controller", t0);
            }
            catch (System.Exception ex)
            {
                Diagnostics.Warn("step:" + __instance.GetInstanceID(),
                    $"Flight step failed for {(__instance.definition != null ? __instance.definition.unitName : __instance.name)} (handed back to the stock AI): {ex}");
            }
            finally
            {
                // Whatever the stock fly-by-wire, the AI or a module above left in the inputs, a non-finite value
                // must not reach the network snapshot (the game logs it as "pitch is infinity" every snapshot).
                Controller.Sanitize(__instance);
            }
        }

        /// <summary>
        /// Never asks an AI aircraft for more g than its structure holds (whatever the stock limit says), and lets a
        /// skilled pilot above the low-altitude floor use up to 1.25 x the stock limit, capped by MaxPullG and the
        /// structure limit. Other fly-by-wire limits are left to the stock filter.
        /// </summary>
        private static void FlyByWirePrefix(ControlsFilter.FlyByWire __instance, Aircraft aircraft, out Saved __state)
        {
            __state = default;
            try
            {
                if (!Settings.Enabled.Value) return;
                if (!Api.IsAi(aircraft) || !Api.IsFixedWing(aircraft) || !Api.IsCombatAi(aircraft)) return;
                float stock = Api.GLimit(__instance);
                if (stock <= 0.1f) return;
                float alpha = Api.AlphaLimit(__instance);
                var profile = Settings.AirframeProfiles.Value ? Profiles.For(aircraft) : null;

                bool governor = Settings.StressGovernor.Value;
                if (governor) Stress.Measure(aircraft);
                float g = stock;
                if (governor)
                {
                    float safe = Stress.SafeG(aircraft, profile);
                    // A NaN estimate (a measurement that has gone bad) must leave the stock limit, not poison the
                    // fly-by-wire: Mathf.Max/Mathf.Clamp pass a NaN straight through.
                    if (float.IsNaN(safe) || float.IsInfinity(safe)) safe = stock;
                    g = Mathf.Min(g, Mathf.Max(3f, safe));
                    // Lift the g limit only in an ordinary turn with energy in hand. Never during a missile defence:
                    // the stock evade already pulls at full effort, and a higher limit there bleeds the jet to a stall.
                    // Never below corner speed either: the stock fly-by-wire clamps its pitch target below corner and
                    // its AoA limiter is the only protection there, so a higher limit only adds pitch rate it will not
                    // meet with lift (this is what stalled jets in slow turning fights).
                    bool lifted = Settings.Limiter.Value && Api.Skilled(aircraft)
                                  && !Api.Defending(aircraft)
                                  && aircraft.radarAlt >= Settings.LowAltitudeFloor.Value
                                  && aircraft.speed >= Api.CornerSpeed(aircraft);
                    if (lifted)
                    {
                        float stockLimit = profile != null && profile.GLimit > 1f ? profile.GLimit : stock;
                        float wanted = Mathf.Min(Settings.MaxPullG.Value, Mathf.Max(stock, stockLimit * 1.25f));
                        g = Mathf.Max(g, Mathf.Min(wanted, safe));
                    }
                }
                if (Mathf.Approximately(g, stock) && Mathf.Approximately(alpha, Api.AlphaLimit(__instance))) return;
                __state = new Saved { Changed = true, G = stock, Alpha = alpha };
                Api.SetGLimit(__instance, g);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("AI fly-by-wire limit failed: " + ex.Message);
            }
        }

        private static void FlyByWirePostfix(ControlsFilter.FlyByWire __instance, Saved __state)
        {
            if (!__state.Changed) return;
            Api.SetGLimit(__instance, __state.G);
            Api.SetAlphaLimit(__instance, __state.Alpha);
        }

        /// <summary>
        /// AutoAim eases its turn and bank by airspeed/corner speed unless effort exceeds 1. A skilled pilot above its
        /// airframe's energy floor gets the full-effort steering; below it the stock, gentler turn lets it rebuild
        /// speed.
        /// </summary>
        private static void AutoAimPrefix(AutopilotPlane __instance, ref float effort)
        {
            try
            {
                if (!Settings.Enabled.Value || !Settings.EnergyFight.Value) return;
                Aircraft aircraft = __instance != null ? __instance.aircraft : null;
                if (!Api.IsAi(aircraft) || !Api.IsFixedWing(aircraft) || !Api.IsCombatAi(aircraft)) return;
                if (aircraft.radarAlt < Settings.LowAltitudeFloor.Value) return;
                if (!Api.Skilled(aircraft)) return;
                // A missile defence (or a break-off/retreat) is steered at full authority on purpose by the stock AI
                // with effort 1: raising effort past 1 there removes its speed-scaled bank limit and turns the evade
                // into a max-rate turn that bleeds the jet to a stall.
                if (Api.Defending(aircraft)) return;
                float corner = Api.CornerSpeed(aircraft);
                float floor = Settings.AirframeProfiles.Value ? (Profiles.For(aircraft)?.EnergyFloor ?? 0.55f) : 0.55f;
                if (aircraft.speed >= corner * floor) effort = Mathf.Max(effort, 1.01f);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("AI energy-fighting effort failed: " + ex.Message);
            }
        }
    }
}
