using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace NoPilotPlus
{
    /// <summary>
    /// Gives every AI pilot better tactics and the mission profiles the stock AI lacks, with no new content of its
    /// own: no squadrons, intros, HUD or radio. Behaviour is decided on the server only, so a client running the mod
    /// against a server without it changes nothing. See docs/DESIGN.md and docs/PHASES.md.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "ki.nopilotplus";
        public const string Name = "No Pilot Plus";
        public const string Version = "0.1.0";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        private Harmony harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Settings.Bind(base.Config);

            harmony = new Harmony(Guid);
            FlightPatches.Apply(harmony);
            Defence.Apply(harmony);
            Jamming.Apply(harmony);
            Shots.Apply(harmony);
            Fight.Apply(harmony);
            Retreat.Apply(harmony);
            Orders.Apply(harmony);
            Survey.Apply(harmony);
            if (Failed.Count > 0)
                Log.LogWarning($"{Name}: {Failed.Count} feature(s) could not be patched and are off: {string.Join(", ", Failed)}.");
            Log.LogInfo($"{Name} {Version} loaded.");
        }

        /// <summary>
        /// Polls the survey request every frame: the [Survey] RunOnNextMission switch may be ticked in Configuration
        /// Manager after the plugin loaded, and a pending request must start as soon as it is seen.
        /// </summary>
        private void Update() => Survey.Poll();

        private void OnDestroy()
        {
            harmony?.UnpatchSelf();
        }

        /// <summary>
        /// Applies one patch on its own so a game update that breaks one feature leaves the rest working. A missing
        /// or failing target is logged once and recorded in <see cref="Failed"/>.
        /// </summary>
        internal static void Patch(string what, System.Reflection.MethodBase target, string prefix = null,
            string postfix = null, Type owner = null)
        {
            if (target == null)
            {
                Log.LogError($"Patch target for '{what}' not found; that feature is off. The game may have updated.");
                Failed.Add(what);
                return;
            }
            try
            {
                Instance.harmony.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(owner ?? typeof(Plugin), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(owner ?? typeof(Plugin), postfix));
            }
            catch (Exception ex)
            {
                Log.LogError($"Patching '{what}' failed; that feature is off. {ex.Message}");
                Failed.Add(what);
            }
        }

        /// <summary>Features whose patch could not be applied.</summary>
        internal static readonly System.Collections.Generic.List<string> Failed = new System.Collections.Generic.List<string>();
    }
}
