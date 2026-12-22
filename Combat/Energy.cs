using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// The energy picture between an aircraft and one opponent, from the airframe profiles (measured or estimated for
    /// any jet): energy height (h + v^2 / 2g), sustained turn ratio and thrust-to-weight ratio. Drives the choice to
    /// commit to a turning fight, extend and come back, or take it vertical.
    /// </summary>
    internal readonly struct EnergyPicture
    {
        public readonly float EnergyLead;   // m of energy height we have over them (negative: they have more)
        public readonly float TurnRatio;    // our sustained turn / theirs
        public readonly float ClimbRatio;   // our thrust-to-weight / theirs
        public readonly float OurTW;

        internal EnergyPicture(float energyLead, float turnRatio, float climbRatio, float ourTW)
        {
            EnergyLead = energyLead;
            TurnRatio = turnRatio;
            ClimbRatio = climbRatio;
            OurTW = ourTW;
        }

        /// <summary>We win a level turning fight.</summary>
        internal bool OutTurns => TurnRatio > 1.08f;
        /// <summary>They win a level turning fight.</summary>
        internal bool OutTurned => TurnRatio < 0.92f;
        /// <summary>We win in the vertical: clearly more thrust for our weight, and enough to climb hard.</summary>
        internal bool OutClimbs => ClimbRatio > 1.25f && OurTW > 0.85f;
        /// <summary>They beat us turning and climbing and we have no energy in hand: do not fight on their terms.</summary>
        internal bool Outmatched => OutTurned && ClimbRatio < 1.05f && EnergyLead < 500f;

        internal static float EnergyHeight(Aircraft a)
        {
            if (a == null || a.rb == null) return 0f;
            float v = a.rb.linearVelocity.magnitude;
            return a.transform.position.y + v * v / (2f * 9.81f);
        }

        internal static EnergyPicture Compare(Aircraft us, Aircraft them)
        {
            var p = Settings.AirframeProfiles.Value ? Profiles.For(us) : null;
            var q = Settings.AirframeProfiles.Value ? Profiles.For(them) : null;
            float ourTurn = p?.SustainedTurn ?? 14f, theirTurn = q?.SustainedTurn ?? 14f;
            float ourTW = p?.ThrustToWeight ?? 0.8f, theirTW = q?.ThrustToWeight ?? 0.8f;
            return new EnergyPicture(
                EnergyHeight(us) - EnergyHeight(them),
                ourTurn / Mathf.Max(theirTurn, 1f),
                ourTW / Mathf.Max(theirTW, 0.05f),
                ourTW);
        }

        public override string ToString() =>
            $"energy {(EnergyLead >= 0 ? "+" : "")}{EnergyLead:0} m, turn x{TurnRatio:0.00}, climb x{ClimbRatio:0.00}" +
            (OutTurns ? ", out-turns them" : OutTurned ? ", out-turned" : "") + (OutClimbs ? ", out-climbs them" : "") + (Outmatched ? ", outmatched" : "");
    }
}
