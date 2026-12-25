using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// One place for every game member the mod reads or writes. Public members are used directly; private ones go
    /// through cached Harmony accessors. A member the game moved logs once and clears its capability flag so the
    /// dependent feature turns off instead of throwing into the simulation.
    /// </summary>
    internal static class Api
    {
        private static bool _warned;

        // ---- Fly-by-wire (ControlsFilter.FlyByWire) -------------------------------------------------

        private static readonly AccessTools.FieldRef<ControlsFilter.FlyByWire, float> GLimitRef =
            TryFieldRef<ControlsFilter.FlyByWire, float>("gLimitPositive");
        private static readonly AccessTools.FieldRef<ControlsFilter.FlyByWire, float> AlphaLimitRef =
            TryFieldRef<ControlsFilter.FlyByWire, float>("alphaLimiter");
        private static readonly AccessTools.FieldRef<ControlsFilter.FlyByWire, float> RollLimitRef =
            TryFieldRef<ControlsFilter.FlyByWire, float>("maxRollAngularVel");

        private static AccessTools.FieldRef<T, F> TryFieldRef<T, F>(string field)
        {
            try
            {
                var info = AccessTools.Field(typeof(T), field);
                if (info == null)
                {
                    if (!_warned)
                    {
                        _warned = true;
                        Plugin.Log.LogWarning($"Api: field '{typeof(T).Name}.{field}' not found; related features are limited.");
                    }
                    return null;
                }
                return AccessTools.FieldRefAccess<T, F>(info);
            }
            catch (Exception ex)
            {
                if (!_warned)
                {
                    _warned = true;
                    Plugin.Log.LogWarning($"Api: could not read '{typeof(T).Name}.{field}'; related features are limited. {ex.Message}");
                }
                return null;
            }
        }

        /// <summary>The fly-by-wire's load-factor limit (g), or 0 if it could not be read.</summary>
        internal static float GLimit(ControlsFilter.FlyByWire fbw) => fbw != null && GLimitRef != null ? GLimitRef(fbw) : 0f;

        /// <summary>
        /// Sets the load-factor limit (g). A non-finite value is ignored: the game's fly-by-wire would multiply it
        /// into its pitch target and write a NaN control input every step (logged as "pitch is infinity" on every
        /// network snapshot), so a bad estimate must leave the stock limit in place.
        /// </summary>
        internal static void SetGLimit(ControlsFilter.FlyByWire fbw, float value)
        {
            if (fbw != null && GLimitRef != null && !float.IsNaN(value) && !float.IsInfinity(value)) GLimitRef(fbw) = value;
        }

        internal static float AlphaLimit(ControlsFilter.FlyByWire fbw) => fbw != null && AlphaLimitRef != null ? AlphaLimitRef(fbw) : 0f;

        /// <summary>Sets the AoA limiter (deg); a non-finite value is ignored, see <see cref="SetGLimit"/>.</summary>
        internal static void SetAlphaLimit(ControlsFilter.FlyByWire fbw, float value)
        {
            if (fbw != null && AlphaLimitRef != null && !float.IsNaN(value) && !float.IsInfinity(value)) AlphaLimitRef(fbw) = value;
        }

        internal static float RollLimit(ControlsFilter.FlyByWire fbw) => fbw != null && RollLimitRef != null ? RollLimitRef(fbw) : 0f;

        internal static ControlsFilter.FlyByWire FlyByWire(Aircraft aircraft)
        {
            try
            {
                var filter = aircraft != null ? aircraft.GetControlsFilter() : null;
                return filter != null ? filter.GetFlyByWire() : null;
            }
            catch
            {
                return null;
            }
        }

        // ---- Aircraft identity and state -------------------------------------------------------------

        /// <summary>
        /// Server-side AI aircraft: no human player attached. The only aircraft the mod may steer. A flight-test
        /// survey subject is excluded: the survey flies it directly and no tactical module may touch it.
        /// </summary>
        internal static bool IsAi(Aircraft a) => a != null && a.IsServer && a.Player == null && !a.disabled && !Survey.IsSubject(a);

        /// <summary>Fixed-wing: anything without the helicopter control filter.</summary>
        internal static bool IsFixedWing(Aircraft a)
        {
            try { return a != null && !(a.GetControlsFilter() is HeloControlsFilter); }
            catch { return false; }
        }

        /// <summary>True while the pilot is in the fixed-wing combat state (not taxi, takeoff, landing or a player).</summary>
        internal static bool IsCombatAi(Aircraft a)
        {
            if (a == null || a.pilots == null) return false;
            foreach (var pilot in a.pilots)
            {
                if (pilot == null || pilot.playerControlled) continue;
                if (pilot.currentState is AIPilotCombatModes) return true;
            }
            return false;
        }

        /// <summary>Mission-editor skill (default 1), clamped to a sane range.</summary>
        internal static float Skill(Aircraft a) => a != null ? Mathf.Clamp(a.skill, 0.05f, 2f) : 1f;

        /// <summary>Bravery (default 0.5), clamped.</summary>
        internal static float Bravery(Aircraft a) => a != null ? Mathf.Clamp01(a.bravery) : 0.5f;

        /// <summary>Pilot is skilled enough for the advanced tactics.</summary>
        internal static bool Skilled(Aircraft a) => Skill(a) >= Settings.AdvancedSkill.Value;

        internal static float CornerSpeed(Aircraft a)
        {
            try
            {
                float corner = a?.GetAircraftParameters()?.cornerSpeed ?? 0f;
                return corner > 20f ? corner : 150f;
            }
            catch { return 150f; }
        }

        internal static Vector3 Velocity(Aircraft a)
        {
            try
            {
                if (a == null) return Vector3.zero;
                if (a.rb != null) return a.rb.linearVelocity;
                return a.transform.forward * a.speed;
            }
            catch { return Vector3.zero; }
        }

        /// <summary>Angle of attack in degrees (positive = nose above the flight path), from the body-frame velocity.</summary>
        internal static float AoA(Aircraft a)
        {
            try
            {
                if (a == null || a.rb == null) return 0f;
                Vector3 lv = a.transform.InverseTransformDirection(Velocity(a));
                return Mathf.Atan2(-lv.y, Mathf.Max(lv.z, 1f)) * Mathf.Rad2Deg;
            }
            catch { return 0f; }
        }

        internal static bool OnGround(Aircraft a) => a != null && (a.radarAlt < 1f || a.speed < 40f);

        // ---- Combat state --------------------------------------------------------------------------

        private static readonly AccessTools.FieldRef<AIPilotCombatModes, Unit> CurrentTargetRef =
            TryFieldRef<AIPilotCombatModes, Unit>("currentTarget");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> AimVelocityRef =
            TryFieldRef<AIPilotCombatModes, bool>("aimVelocity");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, List<Missile>> MissileAlertsRef =
            TryFieldRef<AIPilotCombatModes, List<Missile>>("missileAlerts");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, WeaponInfo> CurrentWeaponInfoRef =
            TryFieldRef<AIPilotCombatModes, WeaponInfo>("currentWeaponInfo");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, TrackingInfo> CurrentTargetTrackingRef =
            TryFieldRef<AIPilotCombatModes, TrackingInfo>("currentTargetTracking");

        /// <summary>Replace the stock combat state's current target and weapon station (used by mission profiles).</summary>
        internal static void SetTarget(AIPilotCombatModes state, Unit target, WeaponStation station, TrackingInfo tracking)
        {
            if (state == null) return;
            try
            {
                if (CurrentTargetRef != null) CurrentTargetRef(state) = target;
                if (CurrentWeaponInfoRef != null) CurrentWeaponInfoRef(state) = station != null ? station.WeaponInfo : null;
                if (CurrentTargetTrackingRef != null) CurrentTargetTrackingRef(state) = tracking;
                var a = AircraftOf(state);
                var wm = a != null ? a.weaponManager : null;
                if (wm == null) return;
                if (station != null) wm.currentWeaponStation = station;
                wm.ClearTargetList();
                if (target != null) wm.AddTargetList(target);
            }
            catch { /* target update only */ }
        }
        private static readonly AccessTools.FieldRef<PilotBaseState, GlobalPosition> DestinationRef =
            TryFieldRef<PilotBaseState, GlobalPosition>("destination");
        private static readonly AccessTools.FieldRef<PilotBaseState, Aircraft> StateAircraftRef =
            TryFieldRef<PilotBaseState, Aircraft>("aircraft");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> FollowTerrainRef =
            TryFieldRef<AIPilotCombatModes, bool>("followTerrain");
        private static readonly AccessTools.FieldRef<AIPilotCombatModes, float> TargetHeightRef =
            TryFieldRef<AIPilotCombatModes, float>("targetHeight");

        /// <summary>The aircraft of a pilot state (taxi, combat, landing).</summary>
        internal static Aircraft AircraftOf(PilotBaseState state)
        {
            if (state == null || StateAircraftRef == null) return null;
            try { return StateAircraftRef(state); }
            catch { return null; }
        }

        /// <summary>Steering override: fly to this destination only (terrain following and height left as set).</summary>
        internal static void SteerDestination(AIPilotCombatModes state, GlobalPosition destination)
        {
            if (state == null || DestinationRef == null) return;
            try { DestinationRef(state) = destination; }
            catch { /* steering only */ }
        }

        /// <summary>Steering override for the AI's combat state: fly to <paramref name="destination"/> with terrain following at <paramref name="height"/>.</summary>
        internal static void SteerTo(AIPilotCombatModes state, GlobalPosition destination, float height)
        {
            if (state == null) return;
            try
            {
                if (DestinationRef != null) DestinationRef(state) = destination;
                if (FollowTerrainRef != null) FollowTerrainRef(state) = true;
                if (TargetHeightRef != null) TargetHeightRef(state) = height;
            }
            catch { /* steering only */ }
        }

        /// <summary>The fixed-wing combat state of an AI aircraft's pilot, or null (taxi, landing, player).</summary>
        internal static AIPilotCombatModes CombatState(Aircraft a)
        {
            if (a == null || a.pilots == null) return null;
            for (int i = 0; i < a.pilots.Length; i++)
            {
                var pilot = a.pilots[i];
                if (pilot == null || pilot.playerControlled) continue;
                if (pilot.currentState is AIPilotCombatModes combat) return combat;
            }
            return null;
        }

        /// <summary>The target the stock combat AI is working on, or null.</summary>
        internal static Unit CombatTarget(AIPilotCombatModes state)
        {
            if (state == null || CurrentTargetRef == null) return null;
            try { return CurrentTargetRef(state); }
            catch { return null; }
        }

        /// <summary>
        /// True while the stock AI is steering by its velocity vector instead of toward a destination: a radar-missile
        /// evade, a break-off or a retreat to standoff. These turns use the autopilot's full-authority path and the
        /// stock limits are tuned for them: never make them harder.
        /// </summary>
        internal static bool VelocityAiming(AIPilotCombatModes state)
        {
            try { return state != null && AimVelocityRef != null && AimVelocityRef(state); }
            catch { return false; }
        }

        /// <summary>True while one or more missiles are tracking this aircraft (the stock evade is active or about to be).</summary>
        internal static bool UnderMissileAttack(AIPilotCombatModes state)
        {
            try
            {
                var alerts = state != null && MissileAlertsRef != null ? MissileAlertsRef(state) : null;
                return alerts != null && alerts.Count > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// True while the AI is in a missile defence of any kind: a missile is tracking it, or it is in a
        /// velocity-steered defensive turn. The stock autopilot pulls at full effort and full authority in these
        /// turns, so the mod must not raise its g limit or its steering authority there: doing so turns too hard,
        /// bleeds all the speed and stalls the jet (it has no energy management once the evade is under way).
        /// </summary>
        internal static bool Defending(Aircraft a)
        {
            var state = CombatState(a);
            return UnderMissileAttack(state) || VelocityAiming(state);
        }

        /// <summary>The side's tracking entry for a unit (missileAttacks counts every friendly missile aimed at it).</summary>
        internal static TrackingInfo Tracking(Aircraft a, Unit target)
        {
            try
            {
                var hq = a != null ? a.NetworkHQ : null;
                return hq != null && target != null ? hq.GetTrackingData(target.persistentID) : null;
            }
            catch { return null; }
        }

        // ---- Optional components --------------------------------------------------------------------

        private static bool _relaxedChecked;
        private static Type _relaxedType;

        /// <summary>Has the game's relaxed-stability canard controller (newer builds or modded jets); false if absent.</summary>
        internal static bool HasRelaxedStability(Aircraft a)
        {
            if (a == null) return false;
            if (!_relaxedChecked)
            {
                _relaxedChecked = true;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = asm.GetType("RelaxedStabilityController", false);
                        if (t != null && typeof(Component).IsAssignableFrom(t)) { _relaxedType = t; break; }
                    }
                    catch { /* keep looking */ }
                }
            }
            if (_relaxedType == null) return false;
            try { return a.GetComponentInChildren(_relaxedType, true) != null; }
            catch { return false; }
        }

        // ---- Structure (joints) ---------------------------------------------------------------------

        /// <summary>
        /// Highest joint load / break load across the aircraft's aero parts (0 when nothing can be read, e.g. in
        /// simple physics where there are no joints).
        /// </summary>
        internal static float WorstJointStress(Aircraft a)
        {
            if (a == null) return 0f;
            float worst = 0f;
            try
            {
                var parts = a.partLookup;
                if (parts == null) return 0f;
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i] is not AeroPart aero) continue;
                    var joints = aero.Joints;
                    if (joints == null) continue;
                    for (int j = 0; j < joints.Length; j++)
                    {
                        var pj = joints[j];
                        Joint joint = pj?.joint;
                        if (joint == null) continue;
                        worst = Mathf.Max(worst, Ratio(joint.currentForce.magnitude, joint.breakForce),
                            Ratio(joint.currentTorque.magnitude, joint.breakTorque));
                    }
                }
            }
            catch { /* no parts this step */ }
            return worst;
        }

        private static float Ratio(float load, float limit) =>
            limit > 0f && !float.IsInfinity(limit) && !float.IsNaN(limit) ? load / limit : 0f;

        // ---- Weapons ---------------------------------------------------------------------------------

        /// <summary>Longest air-to-air missile range the aircraft currently carries, and whether it has guns.</summary>
        internal static void Weapons(Aircraft a, out int guns, out float missileRange)
        {
            guns = 0;
            missileRange = 0f;
            try
            {
                var stations = a?.weaponStations;
                if (stations == null) return;
                for (int i = 0; i < stations.Count; i++)
                {
                    var info = stations[i]?.WeaponInfo;
                    if (info == null) continue;
                    if (info.gun) guns++;
                    else if (info.missile && info.effectiveness.antiAir > info.effectiveness.antiSurface)
                        missileRange = Mathf.Max(missileRange, info.targetRequirements.maxRange);
                }
            }
            catch { /* weapon data optional */ }
        }

        // ---- Attitude helpers -----------------------------------------------------------------------

        /// <summary>Rate-limited angular velocity that turns <paramref name="from"/> toward <paramref name="to"/>.</summary>
        internal static Vector3 Turn(Vector3 from, Vector3 to, float gain, float max = 3f)
        {
            from = from.sqrMagnitude > 1e-6f ? from.normalized : Vector3.forward;
            to = to.sqrMagnitude > 1e-6f ? to.normalized : from;
            Vector3 axis = Vector3.Cross(from, to);
            float angle = Vector3.Angle(from, to) * Mathf.Deg2Rad;
            if (axis.sqrMagnitude < 1e-6f)
            {
                if (angle < 0.1f) return Vector3.zero;
                axis = Vector3.Cross(from, Vector3.up);
                if (axis.sqrMagnitude < 1e-6f) axis = Vector3.Cross(from, Vector3.right);
            }
            return axis.normalized * Mathf.Min(angle * gain, max);
        }

        /// <summary>Roll rate that turns the current up vector toward world up (wings level).</summary>
        internal static Vector3 KeepUp(Vector3 fwd, Vector3 up, float gain)
        {
            Vector3 want = Vector3.up - fwd * Vector3.Dot(Vector3.up, fwd);
            if (want.sqrMagnitude < 1e-4f) return Vector3.zero;
            Vector3 w = Turn(up, want.normalized, gain, 3f);
            return fwd * Vector3.Dot(w, fwd);
        }

        internal static Vector3 FlatOf(Vector3 v, Vector3 fallback)
        {
            v.y = 0f;
            if (v.sqrMagnitude > 1e-4f) return v.normalized;
            fallback.y = 0f;
            return fallback.sqrMagnitude > 1e-4f ? fallback.normalized : Vector3.forward;
        }

        internal static float BankAngle(Vector3 fwd, Vector3 up)
        {
            Vector3 want = Vector3.up - fwd * Vector3.Dot(Vector3.up, fwd);
            return want.sqrMagnitude < 1e-4f ? 0f : Vector3.Angle(up, want);
        }

        // ---- Object lifetimes -----------------------------------------------------------------------

        /// <summary>Drops null keys from a per-aircraft dictionary so destroyed aircraft do not pin it.</summary>
        internal static void Prune<T>(Dictionary<Aircraft, T> map)
        {
            if (map == null || map.Count == 0) return;
            List<Aircraft> dead = null;
            foreach (var key in map.Keys)
            {
                if (key != null) continue;
                dead ??= new List<Aircraft>();
                dead.Add(key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) map.Remove(dead[i]);
        }
    }
}
