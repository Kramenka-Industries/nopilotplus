using BepInEx.Configuration;

namespace NoPilotPlus
{
    /// <summary>
    /// BepInEx settings. The master switch and the pilot-skill threshold are the two the mission author needs;
    /// the rest turn individual behaviours off or tune their limits. Defaults match the design in docs/DESIGN.md.
    /// </summary>
    internal static class Settings
    {
        /// <summary>Master switch: off leaves the stock AI untouched.</summary>
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Mission-editor skill at or above which a pilot flies the advanced tactics.</summary>
        internal static ConfigEntry<float> AdvancedSkill;

        /// <summary>Body-rate controller, auto pull-ups and (later phases) manoeuvres in the FilterInputs hook.</summary>
        internal static ConfigEntry<bool> RateControl;

        /// <summary>Structure governor: cap g by measured joint load so wings stay attached.</summary>
        internal static ConfigEntry<bool> StressGovernor;

        /// <summary>Per-airframe profiles (estimated or measured) driving pull limits and tactics.</summary>
        internal static ConfigEntry<bool> AirframeProfiles;

        /// <summary>Let skilled pilots pull above the stock g limit (up to MaxPullG and the structure limit).</summary>
        internal static ConfigEntry<bool> Limiter;

        /// <summary>Steer at full effort while above the airframe's energy floor.</summary>
        internal static ConfigEntry<bool> EnergyFight;

        /// <summary>Highest g skilled pilots may ask for; the structure governor can still lower it.</summary>
        internal static ConfigEntry<float> MaxPullG;

        /// <summary>Minimum radar altitude (m) for limiter lift and aggressive steering.</summary>
        internal static ConfigEntry<float> LowAltitudeFloor;

        /// <summary>Skill and bravery grow with mission time up to their caps.</summary>
        internal static ConfigEntry<bool> SkillEscalation;

        /// <summary>Skill gained per minute of mission time.</summary>
        internal static ConfigEntry<float> SkillPerMinute;

        /// <summary>Highest skill escalation raises an AI pilot to.</summary>
        internal static ConfigEntry<float> SkillCap;

        /// <summary>Bravery gained per minute of mission time.</summary>
        internal static ConfigEntry<float> BraveryPerMinute;

        /// <summary>Highest bravery escalation raises an AI pilot to.</summary>
        internal static ConfigEntry<float> BraveryCap;

        internal static void Bind(ConfigFile file)
        {
            Enabled = file.Bind("General", "Enabled", true,
                "Use the improved AI. Off leaves the stock AI untouched.");
            AdvancedSkill = file.Bind("General", "AdvancedSkill", 0.8f,
                "Mission-editor skill at or above which a pilot flies the advanced tactics. Lower-skill pilots get the simpler improvements only.");
            MaxPullG = file.Bind("Flight", "MaxPullG", 12f,
                "Highest g a skilled AI pilot may ask for when the airframe holds it. The structure governor can lower this per airframe.");
            LowAltitudeFloor = file.Bind("Flight", "LowAltitudeFloor", 300f,
                "Radar altitude (m) below which AI pilots fly with the stock limits and steering.");
            RateControl = file.Bind("Flight", "RateControl", true,
                "Body-rate control in the FilterInputs hook: auto pull-ups out of dives and (later phases) manoeuvres.");
            StressGovernor = file.Bind("Flight", "StressGovernor", true,
                "Cap AI pulls by measured joint load so an airframe never tears itself apart.");
            Limiter = file.Bind("Flight", "Limiter", true,
                "Skilled AI pilots may pull above the stock g limit, up to MaxPullG or the airframe's structure limit, whichever is lower.");
            AirframeProfiles = file.Bind("Flight", "AirframeProfiles", true,
                "Read each airframe's numbers and derive its fighting style and energy floor; loads BepInEx/config/NoPilotPlus/airframe-profiles.json when present.");
            EnergyFight = file.Bind("Flight", "EnergyFight", true,
                "Skilled AI pilots steer at full effort while above their airframe's energy floor instead of easing off with speed.");
            SkillEscalation = file.Bind("Escalation", "Enabled", true,
                "AI pilots grow more skilled and braver as the mission goes on, from the skill and bravery they spawned with.");
            SkillPerMinute = file.Bind("Escalation", "SkillPerMinute", 0.01f,
                "Skill gained per minute of mission time.");
            SkillCap = file.Bind("Escalation", "SkillCap", 1.5f,
                "Highest skill veteran growth raises an AI pilot to.");
            BraveryPerMinute = file.Bind("Escalation", "BraveryPerMinute", 0.01f,
                "Bravery gained per minute of mission time.");
            BraveryCap = file.Bind("Escalation", "BraveryCap", 0.8f,
                "Highest bravery veteran growth raises an AI pilot to.");
        }
    }
}
