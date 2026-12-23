using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Acting on the mission profile, on top of the stock combat AI and its own release gates:
    /// - Target choice (postfix on AIPilotCombatModes.AssessHQTargets): for profiles whose targets are more specific
    ///   than "whatever the HQ suggests", the candidate list from the side's tracking database is scored with the
    ///   stock CombatAI.AnalyzeTarget opportunity (so only targets a carried weapon can actually engage are
    ///   considered) and weighted by the profile: SEAD favours emitting radars, Anti-ship favours ships, Strike
    ///   favours air defences then high-value units, CAS favours units near friendly ground troops then air
    ///   defences, Intercept and CAP favour aircraft, Escort favours aircraft threatening the protected aircraft.
    ///   Skilled server AI only; the stock pick stands whenever nothing better is found.
    /// - Steering (postfix on AIPilotCombatModes.RunEvadeMode): when the profile has no current target to fly to,
    ///   the stock's destination is replaced with the profile's own: CAP orbits its station, Sweep/Intercept fly
    ///   toward the nearest hostile aircraft (else the station or the nearest mission objective), Escort flies
    ///   trail on the protected aircraft, SEAD closes on the nearest enemy radar. Never while a missile is in the
    ///   air.
    /// </summary>
    internal static class Orders
    {
        private const float CandidateRange = 90000f;

        internal static void Apply(Harmony harmony)
        {
            Plugin.Patch("missions: target choice",
                AccessTools.Method(typeof(AIPilotCombatModes), "AssessHQTargets"),
                postfix: nameof(AssessHQTargetsPostfix), owner: typeof(Orders));
            Plugin.Patch("missions: steering",
                AccessTools.Method(typeof(AIPilotCombatModes), "RunEvadeMode"),
                postfix: nameof(RunEvadeModePostfix), owner: typeof(Orders));
        }

        internal static void Reset() => Steers.Clear();

        private static bool Active(Aircraft a)
        {
            if (a == null || !Settings.Enabled.Value || !Settings.Missions.Value) return false;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a)) return false;
            if (Retreat.IsRetreating(a)) return false;
            return Api.Skilled(a);
        }

        // ---- target choice --------------------------------------------------------------------------

        private static void AssessHQTargetsPostfix(AIPilotCombatModes __instance)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (!Active(a)) return;
                // The stock method may have switched to the transport state (cargo): do not touch that.
                if (a.pilots == null) return;
                if (Api.CombatState(a) != __instance) return;
                // A NoCampaign commander flight's target is its task: the commander sets it (and re-asserts it last).
                if (Interop.IsTasked(a)) return;
                var profile = MissionProfiles.For(a);
                if (profile == null || !PrefersTargets(profile.Kind)) return;
                if (TryPick(a, profile, out var target, out var station, out var tracking))
                    Api.SetTarget(__instance, target, station, tracking);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Mission target choice failed: " + ex.Message);
            }
        }

        private static bool PrefersTargets(MissionKind kind) =>
            kind == MissionKind.Sead || kind == MissionKind.AntiShip || kind == MissionKind.Strike || kind == MissionKind.Cas ||
            kind == MissionKind.Intercept || kind == MissionKind.Cap || kind == MissionKind.Escort;

        /// <summary>
        /// Score every hostile in the side's tracking database that a loaded station can engage with the stock
        /// opportunity model, weight by the profile, and return the best.
        /// </summary>
        internal static bool TryPick(Aircraft a, MissionProfile profile, out Unit target, out WeaponStation station, out TrackingInfo tracking)
        {
            target = null;
            station = null;
            tracking = null;
            var hq = a.NetworkHQ;
            if (hq == null || a.weaponStations == null) return false;
            Vector3 myPos = a.transform.position;
            Aircraft escort = profile.Kind == MissionKind.Escort ? profile.Escort : null;
            if (escort != null && escort.disabled) escort = null;
            Vector3 stationPoint = profile.HasStation ? profile.Station.ToLocalPosition() : Vector3.zero;
            float capRange = profile.Radius > 0f ? profile.Radius : Settings.CapEngageRange.Value;
            var friendlyGround = profile.Kind == MissionKind.Cas ? FriendlyGround(hq) : null;
            float bravery = Mathf.Max(Api.Bravery(a), 0.2f);

            // The commander's plan steers what non-tasked skilled aircraft go for: candidates inside the faction's
            // focus area are preferred, ones outside it are de-prioritised. Nothing changes when there is no focus.
            Interop.TryGetFocusArea(a, out Vector3 focusLocal, out float focusRadius);
            bool hasFocus = focusRadius > 0f;
            float focusR2 = focusRadius * focusRadius;

            float best = 0f;
            try
            {
                foreach (var pair in hq.trackingDatabase)
                {
                    var ti = pair.Value;
                    if (ti == null || !ti.TryGetUnit(out Unit unit) || unit == null || unit.disabled) continue;
                    if (unit.NetworkHQ == null || unit.NetworkHQ == hq || unit is Missile) continue;
                    if (!hq.IsTargetPositionAccurate(unit, 1000f)) continue;
                    Vector3 pos = unit.transform.position;
                    float dist = Vector3.Distance(pos, myPos);
                    float weight = Weight(a, profile, unit, ti, dist, myPos, stationPoint, capRange, escort, friendlyGround);
                    if (weight <= 0f) continue;
                    if (hasFocus)
                    {
                        float dx = pos.x - focusLocal.x, dz = pos.z - focusLocal.z;
                        weight *= dx * dx + dz * dz <= focusR2 ? 2f : 0.5f;
                    }

                    for (int i = 0; i < a.weaponStations.Count; i++)
                    {
                        var st = a.weaponStations[i];
                        var info = st?.WeaponInfo;
                        if (info == null || st.Cargo || st.Ammo <= 0 || info.nuclear) continue;
                        if (st.WeaponInfo.energy) continue;
                        var req = info.targetRequirements;
                        if (dist > Mathf.Max(req.maxRange * 1.2f, 500f)) continue;
                        if (dist > CandidateRange) continue;
                        var res = CombatAI.AnalyzeTarget(st, a, ti, out bool waiting, 0f, dist, 100f);
                        if (waiting || res.opportunity <= 0f) continue;
                        float score = res.opportunity * (1f + res.threat) / Mathf.Max(dist, 500f) * weight;
                        if (dist > req.maxRange * 1.2f) score *= 0.5f;
                        // The stock caution about well-defended targets far beyond reach, softened by bravery.
                        if (score * bravery * 2f < 0.35f && hq.GetAircraftThreat(unit.persistentID) > score * bravery * 2f && dist > req.maxRange * 2f) continue;
                        if (score > best) { best = score; target = unit; station = st; tracking = ti; }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Mission target search failed: " + ex.Message);
            }
            return target != null && station != null;
        }

        /// <summary>Profile weighting for a candidate target; 0 excludes it.</summary>
        private static float Weight(Aircraft a, MissionProfile p, Unit unit, TrackingInfo ti, float dist, Vector3 myPos,
            Vector3 stationPoint, float capRange, Aircraft escort, List<Vector3> friendlyGround)
        {
            bool aircraft = unit is Aircraft;
            bool ship = unit is Ship;
            bool ground = unit is GroundVehicle || unit is Building;
            bool def = unit.definition != null;
            float antiAir = def ? unit.definition.roleIdentity.antiAir : 0f;
            bool airDefence = !aircraft && (antiAir >= 0.3f || (def && unit.definition.roleIdentity.antiMissile >= 0.2f));

            switch (p.Kind)
            {
                case MissionKind.Sead:
                {
                    if (IsEmittingRadar(unit)) return 4f;
                    if (airDefence) return 1.5f;
                    return aircraft ? 1f : 0.4f;
                }
                case MissionKind.AntiShip:
                {
                    if (ship) return 4f;
                    if (aircraft) return 0.2f;
                    return ground ? 0.5f : 0.2f;
                }
                case MissionKind.Strike:
                {
                    if (airDefence) return 2f;
                    if (ship) return 1.5f;
                    if (unit is Building) return 1.5f;
                    if (aircraft) return 0.4f;
                    return 1f + Mathf.Clamp01(ti.GetStrategicPriority());
                }
                case MissionKind.Cas:
                {
                    if (aircraft) return 0.3f;
                    float w = 1f;
                    if (friendlyGround != null && Within(unit.transform.position, friendlyGround, 1500f)) w *= 2.5f;
                    if (airDefence) w *= 1.5f;
                    if (unit is Building) w *= 0.7f;
                    return w;
                }
                case MissionKind.Intercept:
                    return aircraft ? 4f : 0.2f;
                case MissionKind.Cap:
                {
                    if (aircraft) return 3f;
                    return 0.3f;
                }
                case MissionKind.Escort:
                {
                    if (!aircraft) return 0.15f;
                    if (escort != null)
                    {
                        float d = Vector3.Distance(unit.transform.position, escort.transform.position);
                        if (d < Settings.EscortEngageRange.Value) return 4f;
                        return 0.2f;
                    }
                    return 3f;
                }
                default:
                    return 1f;
            }
        }

        private static bool IsEmittingRadar(Unit u)
        {
            try
            {
                return u.radar is Radar r && r.IsOperational();
            }
            catch { return false; }
        }

        private static List<Vector3> FriendlyGround(FactionHQ hq)
        {
            List<Vector3> list = null;
            var all = UnitRegistry.allUnits;
            for (int i = 0; i < all.Count; i++)
            {
                var u = all[i];
                if (u == null || u.disabled || u is Aircraft || u.NetworkHQ != hq) continue;
                if (!(u is GroundVehicle)) continue;
                (list ??= new List<Vector3>()).Add(u.transform.position);
            }
            return list;
        }

        private static bool Within(Vector3 pos, List<Vector3> points, float range)
        {
            if (points == null) return false;
            float r2 = range * range;
            for (int i = 0; i < points.Count; i++)
                if ((points[i] - pos).sqrMagnitude < r2) return true;
            return false;
        }

        // ---- steering -------------------------------------------------------------------------------

        private sealed class Steer
        {
            public bool Valid;
            public GlobalPosition Destination;
            public float Altitude;
            public float Until;
        }

        private static readonly Dictionary<Aircraft, Steer> Steers = new Dictionary<Aircraft, Steer>();

        private static void RunEvadeModePostfix(AIPilotCombatModes __instance, ref GlobalPosition evadeDestination)
        {
            try
            {
                var a = Api.AircraftOf(__instance);
                if (!Active(a)) return;
                if (Defence.Flying(a) || Defence.Masking(a) || Fight.Flying(a)) return;
                // Never override a live missile defence.
                if (Threat.Inbound(a, out _, out _, out float impact, out _) && impact < 12f) return;
                var profile = MissionProfiles.For(a);
                if (profile == null) return;
                // Only a missions.txt profile owns navigation; inferred profiles leave the stock steering alone.
                if (!profile.FromFile) return;
                // A commander flight's steering is its task's: the commander holds it over its area.
                if (Interop.IsTasked(a)) return;
                // Recomputing the profile's steer point (nearest hostile, radar, orbit, escort) scans the side's
                // tracking database: do it 2-3 times a second and reuse the result every step in between.
                float now = Time.time;
                if (!Steers.TryGetValue(a, out var st) || now >= st.Until)
                {
                    if (Steers.Count > 256) Api.Prune(Steers);
                    st = new Steer { Until = now + 0.4f };
                    if (TrySteer(a, profile, __instance, out Vector3 aim, out float altitude))
                    {
                        st.Valid = true;
                        st.Destination = aim.ToGlobalPosition();
                        st.Altitude = altitude;
                    }
                    Steers[a] = st;
                }
                if (!st.Valid) return;
                evadeDestination = st.Destination;
                if (st.Altitude > 0f)
                {
                    Api.SteerTo(__instance, st.Destination, st.Altitude);
                    Api.SteerDestination(__instance, st.Destination);
                }
                else Api.SteerDestination(__instance, st.Destination);
            }
            catch { /* steering only */ }
        }

        /// <summary>
        /// Where a profile wants the aircraft to fly when it has nothing close enough to attack. Return false to
        /// leave the stock destination alone.
        /// </summary>
        private static bool TrySteer(Aircraft a, MissionProfile p, AIPilotCombatModes state, out Vector3 aim, out float altitude)
        {
            aim = default;
            altitude = p.Altitude;
            Vector3 myPos = a.transform.position;
            Vector3 stationLocal = p.HasStation ? p.Station.ToLocalPosition() : Vector3.zero;
            Unit target = Api.CombatTarget(state);
            float targetDist = target != null && !target.disabled ? Vector3.Distance(target.transform.position, myPos) : float.MaxValue;
            float capRange = p.Radius > 0f ? p.Radius : Settings.CapEngageRange.Value;

            switch (p.Kind)
            {
                case MissionKind.Cap:
                {
                    if (target != null && !target.disabled && targetDist < capRange) return false; // stock flies the intercept
                    aim = OrbitPoint(a, stationLocal);
                    return true;
                }
                case MissionKind.Sweep:
                case MissionKind.Intercept:
                {
                    if (target != null && !target.disabled) return false; // stock flies to it
                    // Fly the vector: nearest hostile aircraft's known position, else the station, else the objective.
                    Vector3? hostile = NearestHostilePosition(a);
                    if (hostile.HasValue) { aim = hostile.Value; altitude = myPos.y; return true; }
                    if (p.HasStation) { aim = stationLocal; return true; }
                    return ObjectivePoint(a, out aim, ref altitude);
                }
                case MissionKind.Escort:
                {
                    if (target != null && !target.disabled) return false;
                    Aircraft ward = p.Escort;
                    if (ward == null || ward.disabled) ward = MissionProfiles.FindSupport(a);
                    if (ward == null) return false;
                    Vector3 vel = ward.rb != null ? ward.rb.linearVelocity : ward.transform.forward * ward.speed;
                    Vector3 dir = vel.sqrMagnitude > 25f ? vel.normalized : ward.transform.forward;
                    aim = ward.transform.position - dir * 400f + Vector3.up * 150f;
                    altitude = ward.radarAlt + 150f;
                    return true;
                }
                case MissionKind.Sead:
                {
                    if (target != null && !target.disabled) return false;
                    Vector3? radar = NearestRadarPosition(a);
                    if (radar.HasValue) { aim = radar.Value; altitude = Mathf.Max(myPos.y, 1500f); return true; }
                    return false;
                }
                default:
                    return false;
            }
        }

        /// <summary>A point on a circle around the CAP station; the aircraft's own phase keeps it from sitting still.</summary>
        private static Vector3 OrbitPoint(Aircraft a, Vector3 centre)
        {
            if (centre == Vector3.zero) return a.transform.position + a.transform.forward * 8000f;
            float radius = Settings.CapOrbitRadius.Value;
            float phase = (a.GetInstanceID() & 1023) / 1024f * Mathf.PI * 2f;
            float angle = phase + Time.time * (a.speed / Mathf.Max(radius, 500f));
            return centre + new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
        }

        private static bool ObjectivePoint(Aircraft a, out Vector3 aim, ref float altitude)
        {
            aim = default;
            try
            {
                if (MissionPosition.TryGetClosestPosition(a, out var dest))
                {
                    Vector3 p = dest.ToLocalPosition();
                    p.y = Mathf.Max(p.y, a.transform.position.y);
                    aim = p;
                    altitude = p.y;
                    return true;
                }
            }
            catch { /* no objective data */ }
            return false;
        }

        private static Vector3? NearestHostilePosition(Aircraft a)
        {
            if (a.NetworkHQ == null) return null;
            Vector3? best = null;
            float bestD = float.MaxValue;
            Vector3 myPos = a.transform.position;
            try
            {
                foreach (var pair in a.NetworkHQ.trackingDatabase)
                {
                    var ti = pair.Value;
                    if (ti == null || !ti.TryGetUnit(out Unit u) || !(u is Aircraft) || u.disabled || u.NetworkHQ == a.NetworkHQ) continue;
                    float d = Vector3.Distance(u.transform.position, myPos);
                    if (d < bestD) { bestD = d; best = u.transform.position; }
                }
            }
            catch { /* database changed */ }
            return best;
        }

        private static Vector3? NearestRadarPosition(Aircraft a)
        {
            if (a.NetworkHQ == null) return null;
            Vector3? best = null;
            float bestD = float.MaxValue;
            Vector3 myPos = a.transform.position;
            try
            {
                foreach (var pair in a.NetworkHQ.trackingDatabase)
                {
                    var ti = pair.Value;
                    if (ti == null || !ti.TryGetUnit(out Unit u) || u.disabled || u.NetworkHQ == a.NetworkHQ) continue;
                    if (!IsEmittingRadar(u)) continue;
                    float d = Vector3.Distance(u.transform.position, myPos);
                    if (d < bestD) { bestD = d; best = u.transform.position; }
                }
            }
            catch { /* database changed */ }
            return best;
        }
    }
}
