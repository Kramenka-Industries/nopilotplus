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

        /// <summary>Missile and gun defence for skilled AI pilots (notch, break, jink, masking, countermeasures, counter-missile shots).</summary>
        internal static ConfigEntry<bool> Defence;

        /// <summary>Beam an incoming radar missile and dive into clutter before the last-second break.</summary>
        internal static ConfigEntry<bool> Notch;

        /// <summary>Throttle back (idle) against an infrared missile so the engine cools and flares decoy it.</summary>
        internal static ConfigEntry<bool> HeatManagement;

        /// <summary>Skilled pilots avoid jamming radar missiles (or aircraft carrying them) that home on jamming.</summary>
        internal static ConfigEntry<bool> HomeOnJamAwareness;

        /// <summary>Break and extend when a fighter behind has a gun solution.</summary>
        internal static ConfigEntry<bool> GunDefence;

        /// <summary>Hide behind terrain when a threat is far enough away not to break for.</summary>
        internal static ConfigEntry<bool> TerrainMasking;

        /// <summary>Spend a missile on an incoming missile when the trade is worth it.</summary>
        internal static ConfigEntry<bool> CounterMissiles;

        /// <summary>Air-to-air fighting: hunt state machine, crank/drag, bait.</summary>
        internal static ConfigEntry<bool> Fight;

        /// <summary>Post-stall manoeuvres (defensive Cobra, offensive Kulbit) for airframes that suit them.</summary>
        internal static ConfigEntry<bool> PostStall;

        /// <summary>Skill at which post-stall manoeuvres become available.</summary>
        internal static ConfigEntry<float> PostStallMinSkill;

        /// <summary>Over-the-shoulder radar missile shots while extending or retreating.</summary>
        internal static ConfigEntry<bool> ParthianShots;

        /// <summary>Winchester or low fuel makes an AI aircraft leave the fight.</summary>
        internal static ConfigEntry<bool> Retreat;

        /// <summary>Fuel share at which an AI aircraft leaves the fight.</summary>
        internal static ConfigEntry<float> RetreatFuel;

        /// <summary>Flights hold formation on the way in and break apart into the fight.</summary>
        internal static ConfigEntry<bool> Formation;

        /// <summary>Slot spacing (m) when the mission editor's formation spacing is not usable.</summary>
        internal static ConfigEntry<float> FormationSpacing;

        /// <summary>Distance (m) at which a hostile coming for the flight breaks its formation.</summary>
        internal static ConfigEntry<float> FormationBreakRange;

        /// <summary>Longest (s) a flight holds formation before breaking anyway.</summary>
        internal static ConfigEntry<float> FormationMaxHold;

        /// <summary>Wingmen may peel off after their own targets (cover, support aircraft).</summary>
        internal static ConfigEntry<bool> Wingmen;

        /// <summary>Mission profiles (CAP, sweep, intercept, escort, SEAD, strike, CAS, anti-ship) and missions.txt.</summary>
        internal static ConfigEntry<bool> Missions;

        /// <summary>CAP orbit radius around the station point (m).</summary>
        internal static ConfigEntry<float> CapOrbitRadius;

        /// <summary>CAP engages hostiles within this distance of itself or its station (m) before returning to the orbit.</summary>
        internal static ConfigEntry<float> CapEngageRange;

        /// <summary>Escorts engage hostiles within this distance of the protected aircraft (m).</summary>
        internal static ConfigEntry<float> EscortEngageRange;

        /// <summary>Run the flight-test survey when the next single-player mission loads (clears itself afterwards).</summary>
        internal static ConfigEntry<bool> SurveyRun;

        /// <summary>Comma list of airframe name fragments to survey; empty = every installed fixed-wing airframe.</summary>
        internal static ConfigEntry<string> SurveyOnly;

        /// <summary>Folder for the survey log, CSV and summary; empty = NoPilotPlus-survey under the game root.</summary>
        internal static ConfigEntry<string> SurveyOut;

        /// <summary>Leave the game running when the survey finishes instead of quitting.</summary>
        internal static ConfigEntry<bool> SurveyNoQuit;

        /// <summary>Defer to NoCampaign's commander: its flights keep their task target, steering and retirement.</summary>
        internal static ConfigEntry<bool> RespectExternalTasking;

        /// <summary>Skilled pilots overload air defences with enough missiles in the air at once.</summary>
        internal static ConfigEntry<bool> Saturation;

        /// <summary>Most extra missiles beyond the expected kill count aimed at one air-defence target.</summary>
        internal static ConfigEntry<int> SaturationExtraMax;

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
            Defence = file.Bind("Tactics", "Defence", true,
                "Skilled AI pilots defend against missiles and gun attacks with their own flight control: notch, break, jink, terrain masking, flares and jamming pods.");
            Notch = file.Bind("Tactics", "Notch", true,
                "Skilled AI pilots beam an incoming radar missile and dive into ground clutter while it is still well out, before the final break.");
            HeatManagement = file.Bind("Tactics", "HeatManagement", true,
                "Skilled AI pilots throttle back to idle against an infrared missile (engine heat drives the IR signature, and flares decoy a cooler jet more easily).");
            HomeOnJamAwareness = file.Bind("Tactics", "HomeOnJamAwareness", true,
                "AI pilots avoid jamming a radar missile whose seeker homes on jamming (e.g. AAM-36 Scimitar), or an aircraft carrying such missiles. The chance of making that mistake falls with pilot skill (40% at skill 1.0, 10% at 1.5).");
            GunDefence = file.Bind("Tactics", "GunDefence", true,
                "Skilled AI pilots break across the line of fire of a fighter that has a gun solution on their tail (and extend away when too slow to turn).");
            TerrainMasking = file.Bind("Tactics", "TerrainMasking", true,
                "Skilled AI pilots fly low behind terrain that hides them from a distant missile or pursuer.");
            CounterMissiles = file.Bind("Tactics", "CounterMissiles", true,
                "Skilled AI pilots shoot at an incoming missile with a weapon the game rates anti-missile when the trade is worth the missile.");
            Fight = file.Bind("Tactics", "Fight", true,
                "Skilled AI pilots fight air targets with their own flight control: lead pursuit, yo-yos, merge choice, extend and re-engage, crank and drag against a longer-reaching bandit.");
            PostStall = file.Bind("Tactics", "PostStall", true,
                "Skilled AI pilots fly post-stall manoeuvres in airframes that suit them (defensive Cobra against a fighter closing on the tail, offensive Kulbit for a shot off the nose). Never for departure-prone jets.");
            PostStallMinSkill = file.Bind("Tactics", "PostStallMinSkill", 1.05f,
                "Pilot skill at which post-stall manoeuvres become available (skill grows over a mission with Escalation).");
            ParthianShots = file.Bind("Tactics", "ParthianShots", true,
                "Skilled AI pilots fire a radar-guided missile back over the shoulder at a pursuer while extending or retreating.");
            Retreat = file.Bind("Tactics", "Retreat", true,
                "An AI aircraft with no air-to-air missiles and no gun (or fuel below RetreatFuel) leaves the fight and runs for home instead of landing, shooting back as it goes.");
            RetreatFuel = file.Bind("Tactics", "RetreatFuel", 0.15f,
                "Fuel share at which an AI aircraft leaves the fight.");
            Formation = file.Bind("Teamwork", "Formation", true,
                "Flights (mission-editor aircraft groups) hold formation on the way in: the lead flies a calm ingress, wingmen fly their slots, and the formation breaks apart when a hostile comes for the flight or a missile is in the air.");
            FormationSpacing = file.Bind("Teamwork", "FormationSpacing", 70f,
                "Slot spacing in metres: the lead's wingman sits this far out; trailing slots are stepped back and down. Used when the group's own formation spacing is not usable.");
            FormationBreakRange = file.Bind("Teamwork", "FormationBreakRange", 12000f,
                "A hostile aircraft closing or pointing at any member inside this distance (m) breaks the formation.");
            FormationMaxHold = file.Bind("Teamwork", "FormationMaxHold", 180f,
                "Longest time (s) a flight holds formation before breaking anyway.");
            Wingmen = file.Bind("Teamwork", "Wingmen", true,
                "Skilled wingmen peel off after their own targets once the formation is broken: a hostile on a flight mate's tail, or an unescorted support aircraft. At most half the flight; the lead never leaves its fight.");
            Missions = file.Bind("Missions", "Enabled", true,
                "AI aircraft fly mission profiles: from missions.txt when a rule matches, else inferred from the aircraft's role and loadout. Target choice and station keeping follow the profile; the stock release gates still decide when weapons fire.");
            CapOrbitRadius = file.Bind("Missions", "CapOrbitRadius", 4000f,
                "CAP aircraft orbit their station point on a circle of this radius (m).");
            CapEngageRange = file.Bind("Missions", "CapEngageRange", 25000f,
                "CAP aircraft engage hostiles inside this distance (m) of themselves before returning to the orbit; also the default station radius.");
            EscortEngageRange = file.Bind("Missions", "EscortEngageRange", 15000f,
                "Escorts engage hostiles inside this distance (m) of the aircraft they protect.");
            Diagnostics.Bind(file);
            SurveyRun = file.Bind("Survey", "RunOnNextMission", false,
                "Run the flight-test survey the next time a single-player mission loads: every installed fixed-wing airframe is measured and the results written to BepInEx/config/NoPilotPlus/airframe-profiles.json. The game quits when it finishes and this switch turns itself off.");
            SurveyOnly = file.Bind("Survey", "Only", "",
                "Comma-separated airframe name fragments to survey (empty = every installed fixed-wing airframe). A filtered survey merges into the existing airframe-profiles.json and keeps the fleet-wide numbers.");
            SurveyOut = file.Bind("Survey", "OutputFolder", "",
                "Folder for the survey log, CSV and summary (empty = NoPilotPlus-survey in the game folder).");
            SurveyNoQuit = file.Bind("Survey", "NoQuit", false,
                "Leave the game running when the survey finishes instead of quitting.");
            RespectExternalTasking = file.Bind("Tactics", "RespectExternalTasking", true,
                "When NoCampaign's AI commander is installed, its flights keep their task target, steering and retirement (the commander owns strategy; this mod flies the tactics). Off: behave as if no commander were present.");
            Saturation = file.Bind("Tactics", "Saturation", true,
                "Skilled AI pilots attack an air-defence target with enough missiles in the air at once to overload its interceptors, firing the extra shots themselves when other aircraft have not already put them in the air.");
            SaturationExtraMax = file.Bind("Tactics", "SaturationExtraMax", 3,
                "Most extra missiles beyond the expected number to kill an air-defence target that skilled pilots put in the air at once (limited by the target's own interceptors and their rate of fire).");
        }
    }
}
