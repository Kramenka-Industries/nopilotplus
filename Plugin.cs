using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace NoPilotPlus
{
    /// <summary>
    /// Gives every AI pilot better tactics and the mission profiles the stock AI lacks, with no new content of its
    /// own: no squadrons, intros, HUD or radio. Behaviour is decided on the server only, so a client running the mod
    /// against a server without it changes nothing. See docs/DESIGN.md.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "ki.nopilotplus";
        public const string Name = "No Pilot Plus";
        public const string Version = "0.1.0";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        /// <summary>Master switch: off leaves the stock AI untouched.</summary>
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Pilot skill at or above which advanced tactics (post-stall, crank, drag, SEAD) are flown.</summary>
        internal static ConfigEntry<float> AdvancedSkill;

        private Harmony harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true, "Use the improved AI. Off leaves the stock AI untouched.");
            AdvancedSkill = Config.Bind("General", "AdvancedSkill", 0.8f,
                "Mission-editor skill at or above which a pilot flies the advanced tactics: missile defence, cranking, post-stall manoeuvres, mission profiles. Lower-skill pilots get the simpler improvements only.");

            harmony = new Harmony(Guid);
            Log.LogInfo($"{Name} {Version} loaded.");
        }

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
