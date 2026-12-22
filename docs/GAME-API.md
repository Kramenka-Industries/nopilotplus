# Game API notes

What the mod touches in `Assembly-CSharp.dll` (Nuclear Option 0.35.x; verified against the installed assembly with
`just inspect` and against the 0.35.3 decompilation). Everything reflective lives in `Api.cs`; a member that moves
clears a capability flag and disables one feature instead of throwing into the game loop.

## 1. Aircraft and pilots

| Member | Kind | Notes |
|---|---|---|
| `Aircraft` (base `Unit`) | class | `IsServer` from Mirage `NetworkBehaviour`; AI pilots only exist on the server. |
| `Aircraft.Player` | property | `null` for AI aircraft. The reliable "is AI" test is `IsServer && Player == null`. |
| `Aircraft.pilots[0]` (`Pilot`) | public field | `currentState` is `AIPilotCombatModes` for fixed-wing combat, `AIHeloCombatState` for helicopters, `AIPilotLandingState`/`Takeoff`/`Taxi` around the airfield, `PilotPlayerState` for humans. |
| `Pilot.pilotType` | public field | `Plane`, `Helo`, `Tiltwing`, `VTOL`. |
| `Aircraft.skill` (default 1.0), `bravery` (0.5) | public field | Mission editor sliders, copied in `Spawner.SpawnAircraft`. The mod's difficulty input: skill gates advanced tactics; bravery scales aggression. |
| `Aircraft.radarAlt` | public field (`Unit`) | Height above ground or sea (m), recomputed in the physics step. |
| `Aircraft.speed` | public field (`Unit`) | Airspeed (m/s). Use this rather than `rb.linearVelocity.magnitude` for flight decisions. |
| `Aircraft.rb`, `CockpitRB()` | property / method | Root rigid body and the cockpit's own body (they differ in jointed "complex" physics). |
| `Aircraft.simplePhysics` | public field | True when the aircraft is one rigid body (far from the camera, `PHYSICS_LOD_RANGE = 20 km`). Joints only exist in complex physics. |
| `Aircraft.gForce` | public field | Current load factor, from the pilot's velocity-difference step. |
| `Aircraft.disabled` (`Unit`) | public field | Destroyed/disabled. Never steer it. |
| `Aircraft.definition` | property | `AircraftDefinition`: `unitName`, `jsonKey`, `mass`, `roleIdentity`, `aircraftParameters`, `unitPrefab`. |
| `Aircraft.GetAircraftParameters()` | method | `cornerSpeed`, `maxSpeed`, `aircraftGLimit`, `turningRadius`, `cruiseThrottle`, `landingSpeed`. |
| `Aircraft.GetMaxThrust(out float)`, `GetMaxPower(out float)` | methods | Sum over `IThrustSource`/`IPowerSource` engines; propellers report shaft power. |
| `Aircraft.engines` | public list | `IEngine` (`GetMaxThrust`, `GetThrust`, `GetRPM`). |
| `Aircraft.partLookup` | public list | `UnitPart`s; `UnitPart.mass`; `AeroPart.WingArea`, `AeroPart.Joints` (`PartJoint[]` with `joint`, `breakForce`, `breakTorque`, `connectedPart`, `tensor`). |
| `Aircraft.weaponStations` | public list | `WeaponStation`: `WeaponInfo`, `Ammo`, `FullAmmo`, `Number`, `Cargo`, `Reloading`, `LastFiredTime`. `WeaponInfo`: `gun`, `missile`, `bomb`, `glideBomb`, `nuclear`, `effectiveness` (`RoleIdentity`: `antiAir`, `antiSurface`, `antiMissile`, `antiRadar`), `targetRequirements` (`minRange`, `maxRange`), `muzzleVelocity`, `maxSpeed`, `pK`. |
| `Aircraft.weaponManager` | public field | `WeaponManager`: `Fire()`, `FireGuns()`, `SetActiveStation(byte)`, `ClearTargetList()`, `AddTargetList(Unit)`, `currentWeaponStation`. `WeaponManager.Fire`/`FireGuns` are the choke points every shot passes through. |
| `Aircraft.countermeasureManager`, `GetMissileWarningSystem()` | field / method | `CountermeasureManager.PopFlares()`, `GetFlareAmmoProportion()`, `MissileWarning` with `onMissileWarning`. Individual `FlareEjector`s (`Countermeasure`, `ammo`). |
| `Aircraft.GetInputs()` | method | The shared `ControlInputs` object (`pitch`, `roll`, `yaw`, `throttle`, `brake`, `customAxis1`) the autopilot and the AI write. |
| `Aircraft.GetControlsFilter()` | method | `ControlsFilter` or `HeloControlsFilter` (subclass; use `is HeloControlsFilter` to tell rotorcraft). |
| `Aircraft.FilterInputs()` | method | Called every step after the AI/autopilot writes `GetInputs()`: runs `controlsFilter.Filter(...)`, which includes the fly-by-wire. A **postfix hook here** writes the control surfaces after the game's FBW: full authority, so the mod must enforce its own AoA/g limits. |
| `Aircraft.IsAutoHoverEnabled()`, `gearDeployed` | methods/field | Suppress auto-hover and ground steering in `ControlsFilter.Filter`. |
| `Aircraft.transform` (`Unit`) | property | Root transform (same object as `rb.transform`). Use `a.transform.forward/up/right` for attitude; `InverseTransformDirection` for body rates. |
| `Aircraft.IsServer`, `LocalSim`, `remoteSim` (`NetworkBehaviour`/`Unit`) | properties | Write gates. |

## 2. Flight control

`ControlsFilter.FlyByWire` (nested public class, namespace global):

| Member | Kind | Notes |
|---|---|---|
| `Enabled` | public field | False for aircraft with no fly-by-wire; the filter is skipped entirely then. |
| `gLimitPositive` | private float | Stock load-factor limit (e.g. 9). `GetGLimit()` / `SetGLimit()` are public; private `FieldRef` is used to save/restore around the stock filter. |
| `alphaLimiter`, `alphaLimiterStrength` | private float | AoA limiter (deg) applied near corner speed. |
| `maxRollAngularVel`, `maxPitchAngularVel` | private float | Rate caps. Default roll 6 rad/s. |
| `cornerSpeed` | private float | FBW corner speed (not the same as `AircraftParameters.cornerSpeed`). |
| `Filter(Aircraft, ControlInputs, Vector3 localAngularVelocity, bool stabilityAssist)` | public method | Computes the pitch adjuster from the g limit (`targetPitchAngVel = pitch * gLimitPositive * 9.81 / max(speed, cornerSpeed * 0.75)`), the AoA limiter, and a PI+D loop; writes filtered `inputs.pitch/roll/yaw`. |

Hook: prefix/postfix on `FlyByWire.Filter` to cap and optionally raise `gLimitPositive` per aircraft. The stock limit
is not a safe promise: some airframes shed wings below it at high speed, hence the stress governor.

`AutopilotPlane.AutoAim(GlobalPosition toDestination, bool aimVelocity, bool ignoreCollisions, bool runwayAlign,
float effort, float bankAllowed, bool followTerrain, float altitudeHold, Vector3 targetVel)` (override of
`Autopilot.AutoAim`): the stock AI's steering. `effort > 1` makes it fly at full turn rate regardless of airspeed
(`num3 = clamp01(airspeed / cornerSpeed)` otherwise). Hook: prefix with `ref float effort` to scale aggression with
energy, only above a speed floor.

`Autopilot` (base) writes `controlInputs` and calls `aircraft.FilterInputs()`. The AI's flight state calls it via
`aircraft.autopilot` (`AutopilotPlane` for fixed wing, `AutopilotHelo` for rotorcraft).

## 3. Combat AI

`AIPilotCombatModes : PilotBaseState` — private state, reachable through `PilotBaseState.aircraft` and reflection:

| Member | Notes |
|---|---|
| `attackMode` (private enum) | `FlyingToTarget`, `BreakOffAttack`, `RetreatStandoff`, `NoTarget`, `Bombing`, `GlideBombing`, `Jammer`, `EnergyWeapon`, `LongRangeLaser`, `UsingMissiles`, `UsingLaserGuided`, `UsingFixedGuns`. |
| `evadeMode` (private enum) | `None`, `IR`, `Radar`. |
| `currentTarget`, `targetDist`, `targetAngle`, `currentWeaponInfo`, `targetSearchResults` | Private. `CombatAI.TargetSearchResults` struct (`target`, `chosenWeaponStation`, `opportunity`, `outOfAmmo`, `waitingForAlliedAttacks`). |
| `lastFiredTime`, `lastGunFiredTime`, `missileReactTime`, `breakOffTimer`, `notchingCooldown` | Private timers the AI uses; `UseMissiles` gates on `Time.time - lastFiredTime > 2.5`. |
| `missileAlerts` | Private `List<Missile>` kept by `AICombat_OnRegisterMissile` / `OnDeregisterMissile`. |
| `FixedUpdateState(Pilot)` | Calls `RunAttackMode()` then `RunEvadeMode(outGlobalPosition)` and steers with the autopilot. |
| `ChooseCombatMode`, `AssessHQTargets`, `ManageTarget`, `FlyToTarget`, `UseMissiles`, `UseFixedGuns`, `UseBombs`, `UseGlideBombs`, `UseLaserGuided`, `RunAttackMode`, `RunEvadeMode`, `EvadeModeIR`, `EvadeModeRadar`, `EjectionCheck` | Private methods; hooks for missions, shots, defence and ejection. |
| `On1sCheck`, `On2sCheck`, `On5sCheck`, `On10sCheck` (from `Pilot` events) | Low-rate decisions: `ChooseCombatMode` runs on the 1 s check. |

`AIHeloCombatState` has its own `CombatMode` enum and `desiredHeight`, `currentTarget` (private) — helicopters do not
use `AIPilotCombatModes`; they are handled by the helicopter profile instead.

`CombatAI` (static): target search and weapon opportunity scoring (`AssessTargetOpportunity`, `GetSafeStandoffDist`,
`GetExclusionRadius`, `ChooseHQTarget`). The stock scoring already picks the weapon and target; missions only weigh the
priorities, not the release gates.

`Pilot`/`PilotBaseState`:

- `Pilot.SwitchState(PilotBaseState)` moves between taxi/takeoff/combat/landing states.
- `Pilot.On1sCheck` etc. events fire in `SlowCheck_*`.
- `Pilot.currentState` is public.
- `Pilot.playerControlled` marks human pilots.
- `Pilot.Pilot_OnInitialize` starts the AI state only on the server (`aircraft.IsServer`) with no player.

## 4. Groups, formations, orders

| Type | Members | Use |
|---|---|---|
| `UnitGroup` (`NetworkBehaviour`) | `groupUniqueName`, `leaderID`, `members` (`SyncDictionary<PersistentID, UnitGroupMember>`), `unitGroupType` (`None/Vehicle/Ship/Aircraft`), `Formation` (`UnitFormation`), `slowestMember`, `fastestMember`, `isGroupEnabled` | A mission-editor group at runtime. `members` keyed by `PersistentID`; `UnitGroupMember` has `Unit unit`, `Vector3 unitGroupOffset`, `bool detached`. |
| `UnitGroupMember` | `unit`, `unitGroupOffset`, `detached` | Slot offset in the formation. |
| `UnitFormation` | `formationShape` (`FormationShape`), `formationSpacing` | `None`, `Column`, ... `Rings` (ships). Lead is `UnitGroup.leaderID`. |
| `UnitGroupRegistry` | `TryGetGroup`, `allUnitGroups` (static on `UnitGroup`) | Lookup by group name. |
| `UnitCommand` | `SetDestination(GlobalPosition, bool playerCommand, bool isFormationCommand)`, `ProcessSetDestination` event, `currentCommand` (private struct: `time`, `position`, `player`, `isUnitGroupCommand`) | The player's orders. `FromPlayer`/`player != null` means a human commanded it; mission logic must not fight it. |
| `Spawner` | `SpawnAircraft(..., float skill, float bravery)`, `GetOrCreateUnitGroup`, `CreateUnitGroup` | How `SavedUnitGroup` becomes a runtime group; `skill`/`bravery` are set here. |
| `MissionManager` | `SetMission`, `CurrentMission`, `MissionTime` | Mission load/reset and time source (no wall-clock dependence). |
| `FactionHQ` | `trackingDatabase` (`PersistentID -> TrackingInfo`), `FactionHQ.ReportKillAction` etc. | The side's sensor picture. |

`SavedUnitGroup`/`SavedFormation`/`SavedUnit` are the mission-editor data; `MissionManager.CurrentMission`
(`NuclearOption.SavedMission.Mission`) exposes the loaded mission's `unitGroups` and units (by `UniqueName`).

## 5. Weapons, seekers, defence (for later phases)

- `Missile` (`Unit`): `IsRadarGuided`-style checks need the seeker type. The game's ARH/SARH missiles have no
  minimum radar return in `targetRequirements`; detect radar guidance from the seeker component on the weapon prefab
  (`ARHSeeker`, `SARHSeeker`, `IRSeeker` under `Missile` descendants), not from `minRadarReturn`.
- `RadarJammer` / `Radar` (`Aircraft`, `Ship`, `Vehicle`): `RadarJammer` self-protection; `Radar.GetRadarRange()`,
  `RadarLocator` for passive detection. `Aircraft.OnRadarWarning` event (`Radar`, `Unit emitter`, `float power`,
  `bool detected`, `bool isTarget`).
- `TargetDetector` (`Aircraft.EOTS`, `defaultRadar`): `detect` and `detectedTargets`; side-wide sharing via
  `RpcUpdateTrackingInfo`. `TargetCalc.LineOfSight`, `PhysicsLayers.StaticsMask` for terrain masking.
- `CountermeasureManager`: `PopFlares()`, `GetFlareAmmoProportion()`. `FlareEjector` has `ammo`.
- `WeaponManager.Fire()` / `FireGuns()`: every shot (player and AI) goes through here; the reference mod's
  "hold fire" is a patch on these.

## 6. Physics and terrain

- `Aircraft.CheckPhysicsLod()` (private): switches `simplePhysics` by camera distance (`PHYSICS_LOD_RANGE = 20 km`);
  `SetSimplePhysics()` / `SetComplexPhysics()` are public. Do not assume joints exist in simple physics or that a
  structure reading from one mode holds in the other.
- `Aircraft.radarAlt`: computed from a downward raycast (`PhysicsLayers.StaticsMask`), clamped to sea level.
- `TerrainWarningSystem(aircraft)` (in `Aircraft.autopilot`'s plane, etc.) gives terrain urgency and a waypoint for
  terrain following.
- `Datum.origin` / `GlobalPosition`: world positions are local to the scene origin; convert with
  `transform.GlobalPosition()` / `GlobalPosition.ToLocalPosition()` as the game does.

## 7. Development tooling

`just inspect <type> [method]` prints types, fields and method signatures from the installed
`Assembly-CSharp.dll` (and the IL for a method). The decompiled 0.35.3 sources next to this repo
(`../decompiled_NO_0.35.3`) are the readable reference for method bodies; the installed assembly is the truth for
member names.
