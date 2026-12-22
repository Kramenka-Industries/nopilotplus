using System;
using System.Collections.Generic;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Overloading air defences. The stock AI fires at a target only until the expected number of missiles to kill it
    /// (damage tolerance / pK) is in the air, then holds off; a defence with interceptors shoots those down and the
    /// attack repeats. A skilled pilot instead wants more missiles in the air at once than the defence can stop:
    /// - the side's tracking entry for the target counts every friendly missile already aimed at it, so aircraft
    ///   already coordinate: whoever sees fewer in the air than needed adds one;
    /// - the needed count is the expected kill count plus the shots the target's own anti-air / anti-missile
    ///   stations can fire during the missile's flight time, capped by SaturationExtraMax;
    /// - only targets the game rates as air defences (role antiAir / antiMissile) and that have armed anti-air or
    ///   anti-missile stations are saturated;
    /// - a shot is only taken when the stock release gates pass: armed missile station ready, in range, aligned,
    ///   line of sight when required, known position accurate enough, above the minimum launch speed.
    /// The stock AI's own firing path is untouched: it does the first shots; this adds the ones it deliberately holds
    /// back.
    /// </summary>
    internal static class Salvo
    {
        private sealed class State
        {
            public float NextCheck;
            public Unit Target;
            public float LoggedUntil;
            public int LoggedInFlight;
        }

        private const float CheckInterval = 0.5f;   // s between shots for one aircraft (the station's own fireInterval also gates)
        private const float MinRange = 300f;        // m
        private const float TargetAccuracy = 100f;  // m: how current the known position must be

        private static readonly Dictionary<Aircraft, State> States = new Dictionary<Aircraft, State>();

        internal static int SalvoShots;

        internal static void Reset()
        {
            States.Clear();
            SalvoShots = 0;
        }

        /// <summary>Called from the Aircraft.FilterInputs postfix for every AI aircraft.</summary>
        internal static void Tick(Aircraft a)
        {
            if (!Settings.Enabled.Value || !Settings.Saturation.Value) return;
            if (!Api.IsAi(a) || !Api.IsFixedWing(a) || !Api.IsCombatAi(a) || Api.OnGround(a)) return;
            if (!Api.Skilled(a)) return;

            if (!States.TryGetValue(a, out var state))
            {
                if (States.Count > 128) Api.Prune(States);
                state = new State();
                States[a] = state;
            }
            float now = Time.time;
            if (now < state.NextCheck) return;
            state.NextCheck = now + CheckInterval;

            try
            {
                if (Retreat.IsRetreating(a)) { state.Target = null; return; }
                var combat = Api.CombatState(a);
                var target = Api.CombatTarget(combat);
                if (target == null || target.disabled || !IsAirDefence(target))
                {
                    state.Target = null;
                    return;
                }

                var hq = a.NetworkHQ;
                if (hq == null || !hq.IsTargetPositionAccurate(target, TargetAccuracy)) return;
                var tracking = Api.Tracking(a, target);
                if (tracking == null) return;

                var station = PickStation(a, target, out WeaponInfo info, out float dist);
                if (station == null || info == null) return;

                int needed = Needed(a, target, station, info, dist);
                int inFlight = tracking.missileAttacks;
                if (inFlight >= needed) return;

                // What the target can throw back decides how many are needed; no defending shots means no overkill.
                Fire(a, station, target);
                SalvoShots++;
                if (state.Target != target || state.LoggedInFlight != needed || now > state.LoggedUntil)
                {
                    state.Target = target;
                    state.LoggedInFlight = needed;
                    state.LoggedUntil = now + 15f;
                    string name = a.definition != null ? a.definition.unitName : a.name;
                    string targetName = target.definition != null ? target.definition.unitName : target.name;
                    Plugin.Log.LogInfo($"Salvo {name}: {info.weaponName} at {targetName}, {inFlight + 1} of {needed} in the air " +
                                       $"(kill needs {AttacksNeeded(info, target)}, defence can fire {needed - AttacksNeeded(info, target)}), {dist:0} m.");
                }
            }
            catch (Exception ex)
            {
                state.NextCheck = Time.time + 5f;
                Plugin.Log.LogWarning("Salvo check failed: " + ex.Message);
            }
        }

        /// <summary>True for a unit the game rates as an air defence: anti-air or anti-missile role weight above zero.</summary>
        private static bool IsAirDefence(Unit u)
        {
            if (u == null || u is Aircraft || u is Missile || u.definition == null) return false;
            var role = u.definition.roleIdentity;
            return role.antiAir >= 0.25f || role.antiMissile >= 0.2f;
        }

        private static int AttacksNeeded(WeaponInfo info, Unit target)
        {
            float needed = info.CalcAttacksNeeded(target);
            return Mathf.Max(Mathf.CeilToInt(needed), 1);
        }

        /// <summary>
        /// Shots the target can fire at incoming missiles during their flight time: armed anti-missile / anti-air
        /// stations, limited by their ammo and rate of fire. Capped by SaturationExtraMax.
        /// </summary>
        private static int DefenceShots(Unit target, WeaponInfo incoming, float dist)
        {
            float speed = Mathf.Max(incoming.GetMaxSpeed(), 100f);
            float flightTime = dist / speed;
            int shots = 0;
            var stations = target.weaponStations;
            if (stations == null) return 0;
            for (int i = 0; i < stations.Count; i++)
            {
                var station = stations[i];
                var info = station?.WeaponInfo;
                if (info == null || station.Ammo <= 0 || station.Cargo) continue;
                bool antiMissile = info.effectiveness.antiMissile >= 0.2f;
                bool antiAir = info.effectiveness.antiAir >= 0.5f;
                if (!antiMissile && !antiAir) continue;
                // A weapon that cannot reach a fast incoming missile in the air (e.g. an altitude-limited one) is
                // ignored; the game's own interceptors fire at whatever its target search allows.
                if (info.targetRequirements.maxSpeed > 0f && speed > info.targetRequirements.maxSpeed) continue;
                float interval = Mathf.Max(info.fireInterval, 0.25f);
                int canFire = 1 + Mathf.FloorToInt(flightTime / interval);
                shots += Mathf.Min(station.Ammo, canFire);
            }
            return Mathf.Clamp(shots, 0, Mathf.Max(0, Settings.SaturationExtraMax.Value));
        }

        private static int Needed(Aircraft a, Unit target, WeaponStation station, WeaponInfo info, float dist)
        {
            int kill = AttacksNeeded(info, target);
            int defence = DefenceShots(target, info, dist);
            if (defence <= 0) return kill;
            // Bravery: the bold commit the whole salvo; the cautious add fewer.
            float share = Mathf.Lerp(0.5f, 1f, Api.Bravery(a));
            return kill + Mathf.Max(1, Mathf.CeilToInt(defence * share));
        }

        /// <summary>The station to fire from: an armed air-to-surface (or anti-radar) missile that passes every stock release gate.</summary>
        private static WeaponStation PickStation(Aircraft a, Unit target, out WeaponInfo chosen, out float dist)
        {
            chosen = null;
            dist = 0f;
            var stations = a.weaponStations;
            if (stations == null || target == null) return null;
            Vector3 aPos = a.transform.position;
            Vector3 tPos = target.transform.position;
            Vector3 toTarget = tPos - aPos;
            dist = toTarget.magnitude;
            if (dist < MinRange) return null;
            Vector3 dir = dist > 0.01f ? toTarget / dist : a.transform.forward;

            var current = a.weaponManager != null ? a.weaponManager.currentWeaponStation : null;
            WeaponStation best = null;
            float bestScore = -1f;
            for (int i = 0; i < stations.Count; i++)
            {
                var station = stations[i];
                var info = station?.WeaponInfo;
                if (info == null || station.Ammo <= 0 || station.Cargo || station.Reloading) continue;
                if (!info.missile || info.bomb || info.gun || info.nuclear) continue;
                if (info.effectiveness.antiSurface < 0.2f && info.effectiveness.antiRadar < 0.2f) continue;
                // The game's own opportunity rating: the weapon's role weights applied to the target's type weights.
                if (target.definition.GetOpportunity(info.effectiveness) <= 0.05f) continue;
                if (!station.Ready() || station.SalvoInProgress) continue;
                var req = info.targetRequirements;
                if (dist > req.maxRange * 0.95f || dist < Mathf.Max(req.minRange, MinRange)) continue;
                if (a.speed < req.minOwnerSpeed) continue;
                if (Vector3.Angle(a.transform.forward, dir) > req.minAlignment) continue;
                if (req.lineOfSight && !target.LineOfSight(aPos, 1000f)) continue;
                float floor = req.minAltitude * dist / Mathf.Max(req.maxRange, 1f);
                if (target.radarAlt < floor || target.radarAlt > req.maxAltitude) continue;
                float score = station == current ? 100f : 0f;
                score += info.effectiveness.antiRadar >= 0.5f && target.definition.roleIdentity.antiRadar > 0f ? 10f : 0f;
                score += info.pK;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = station;
                    chosen = info;
                }
            }
            return best;
        }

        private static void Fire(Aircraft a, WeaponStation station, Unit target)
        {
            var wm = a.weaponManager;
            if (wm == null) return;
            wm.ClearTargetList();
            wm.AddTargetList(target);
            if (wm.currentWeaponStation != station) wm.SetActiveStation(station.Number);
            wm.Fire();
        }
    }
}
