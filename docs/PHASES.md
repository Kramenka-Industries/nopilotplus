# Implementation phases and notes

Companion to [DESIGN.md](DESIGN.md) (what and why) and [GAME-API.md](GAME-API.md) (the members hooked). Each phase
ends with a build and a check that nothing in the stock game regressed. Status is at the top of each phase.

Guiding rules for every phase:

- Server only: every sim write is behind `Api.IsAi(aircraft)` (`IsServer && Player == null`) or an explicit
  server check. A client without the mod (or the mod on a stock server) must see zero change.
- Every Harmony target goes through `Plugin.Patch`, which logs and disables one feature if the game moved it.
- All game state is read through `Api.cs`; private members by cached `Accessors`/`FieldRef`, never layout offsets.
- Log a feature's decisions at `Info` only on state changes, never per frame. Per-frame work is one dictionary
  lookup and arithmetic; no allocations in `FixedUpdate`/`FilterInputs`.
- Pull limits are enforced before the airframe is asked to exceed them: the controller caps pitch rate by safe g at
  the current speed, and the structure governor caps by measured joint load.

## Phase 0 — scaffold (done)

Git repo, `justfile` (`build`, `install`, `inspect`), `NoPilotPlus.csproj` (netstandard2.1, C# latest, references
from the installed game folder), `tools/AssemblyInspector`, `Plugin.cs` with the safe `Plugin.Patch` registry and
`Config`, design docs.

## Phase 1 — flight control and airframe profiles (done; in-game checks pending)

Goal: every server AI aircraft flies with airframe-appropriate limits, never exceeds its structure, recovers from a
dive into the ground, and fights better when it has energy. This is the foundation the later manoeuvres drive.

Files and responsibilities:

- `Api.cs` — capability-checked accessors:
  - `IsAi(a)`: `a.IsServer && a.Player == null && !a.disabled`.
  - `IsFixedWing(a)`: `GetControlsFilter()` is not `HeloControlsFilter`.
  - `IsCombatAi(a)`: pilot `currentState is AIPilotCombatModes` (excludes taxi/takeoff/landing/player).
  - `FlightSkill(a)`: `a.skill` clamped; `Skilled(a)`: `skill >= AdvancedSkill`.
  - `FlyByWire` private fields (`gLimitPositive`, `alphaLimiter`, `maxRollAngularVel`) through `FieldRef`.
  - `Aircraft.GetInputs()`, `CockpitRB()`, `GetAircraftParameters()`, `GetMaxThrust`, `GetMaxPower`.
  - `RelaxedStabilityController` lookup by type name (optional; absent in 0.35.x, present in newer/modded builds).
- `Flight/Airframes.cs` — `AirframeProfile` and `Profiles`:
  - Static read from the live aircraft: mass (parts sum, else `definition.mass`, else `rb.mass`), wing area
    (`AeroPart.WingArea` sum), thrust (`GetMaxThrust`, engine fallback; propeller `power * 0.8 / cornerSpeed`),
    corner/top speed and g limit (`AircraftParameters`), FBW AoA/g/roll limits, thrust vectoring (any engine
    component with a `Vector3 thrustVectoring` field, `x != 0`), relaxed stability, guns, longest air-to-air missile
    range, `roleIdentity.antiAir`.
  - Measured store: `BepInEx/config/NoPilotPlus/airframe-profiles.json` (same shape as the reference mod so a file
    from its survey can be reused). Measured values replace estimated ones per airframe.
  - Estimator coefficients from the reference survey (AI-NOTES): sustained turn, bleed, acceleration, roll, slow
    pitch; fleet thresholds (turn fighter 14.5 deg/s, fleet accel 6.5 m/s²) overridable from the store.
  - Derived tactics: `Style` (`striker`/`turn`/`interceptor`/`heavy`/`energy`/`balanced`), `HuntRateScale`,
    `EnergyFloor`, `ExtendAndReengage`, `BreakEarly`, `PostStallSuits`, `JoustAverse`, `Departs`.
  - Cached per airframe key (`jsonKey` or name); logged once at creation. Not cached while `weaponStations` is empty
    (loadout not initialised yet).
- `Flight/Stress.cs` — the structure governor:
  - `Structure` per live aircraft: worst joint `currentForce/breakForce` (torque likewise), `Kg`/`Kq` worst readings
    (`stress = g * (Kg + Kq * v²)`), breaking g at speed = `1 / max(Kg, Kq v²)`, 1%/s decay to 90% of the worst
    reading. Readings only in complex physics (`!simplePhysics`), aero parts with joints.
  - `SafeG(a)`: `AdvancedMaxG` (default 12) capped by 70% of breaking g at the current speed, eased down to half as
    joint stress goes 60%→90%. Easing fallback when no measurement yet: 1.5 x the stock g limit (estimated break)
    capped at `AdvancedMaxG`.
  - `RushG(a)`: 95% of breaking g (5–9 g) for a ground pull-out; `GroundRush(a, out need)`: dive angle and the
    height needed to pull out at 85% of `RushG`, plus a second of reaction; true when `radarAlt < need * 1.5 + 50`.
- `Flight/Controller.cs` — body-rate control and attitude helpers:
  - `ApplyRates(a, worldOmega, throttle, k)`: transform world angular velocity into the cockpit frame, clamp
    rates (pitch ±3, yaw ±2, roll ±5 rad/s), cap pitch by `SafeG * 9.81 / speed` while the wing flies (AoA < 25°)
    or always above 170 m/s, slow the rudder and roll above 170 m/s with dynamic pressure, then proportional
    surface commands with the game's signs (pitch/yaw `-3 (rate - target)`, roll `+1.2 (rate - target)`).
  - `Sanitize(a)`: replaces a non-finite control input with a neutral one; called in the `finally` of the
    `FilterInputs` postfix for every AI aircraft, also when the mod is not steering it. The game compresses the
    inputs into half floats for its network snapshot and reads a NaN back as infinity, logging `pitch is infinity`
    for every snapshot (the game's own fly-by-wire/AI leave that NaN when the simulation state has gone bad);
    `ApplyRates` never writes one (a non-finite command or angular velocity is flown wings level) and
    `SetGLimit`/`SetAlphaLimit` ignore a non-finite limit so the fly-by-wire cannot be poisoned either.
  - `Turn(from, to, gain, max)` axis-angle turn, `KeepUp` roll-to-level, `FlatOf`, `BankAngle`, `AoA`, `PullUp`.
  - `Hook(a)` (called from the `FilterInputs` postfix): ground-rush pull-up for combat AI; later phases add
    manoeuvres here in priority order (deconflict → defence → manoeuvre → hunt).
- `Flight/Escalation.cs` — veteran growth: each AI aircraft's skill and bravery rise from their spawn values by a
  per-minute rate up to caps (defaults skill +0.01/min to 1.5, bravery +0.01/min to 0.8), measured from mission
  time; a mission-scripted change (ModifyUnitOutcome) re-bases the aircraft so the script stays in charge. Runs from
  the `FilterInputs` postfix, at most once a second per aircraft. Settings are in the `[Escalation]` section.
- `Flight/Patches.cs` — Harmony entry points:
  - `Aircraft.FilterInputs` postfix → `Controller.Hook`.
  - `ControlsFilter.FlyByWire.Filter` prefix/postfix → limiter: for AI aircraft, cap `gLimitPositive` at `SafeG`
    (never ask more than the airframe takes, whatever the stock limit says); skilled pilots may also raise it to
    `min(AdvancedMaxG, 1.25 x stock g limit)` when they have the energy and height (radar alt > 300 m).
  - `AutopilotPlane.AutoAim` prefix → energy floor: skilled AI above `cornerSpeed * profile.EnergyFloor` gets
    `effort = max(effort, 1.01)`; below it the stock proportional turn lets it rebuild speed.
  - Optional structure log line at first measurement (`<name> structure: joints at N% of break load at X g, ...`).
  - `FilterInputs` postfix also calls `Escalation.Update`.

Checks: `just build`; in a free-flight or quick mission with AI jets, log shows one profile line per airframe and a
structure line on the first fast pull; no wing losses in a multi-minute furball; ground-rush pull-ups on a low
dive; helicopter and player aircraft untouched.

Shop-floor notes:

- **The g cap is not optional in a defensive turn.** Removing the AoA-based escape hatch from `ApplyRates` (a cap
  gated on "AoA under 25 deg or fast" left a slow jet past 25 deg AoA uncapped) and adding the `PullGovernor`
  (pull fades past the AoA limit and below corner speed) to break and jink is what stops a break from stalling the
  jet. Only an explicit post-stall manoeuvre passes `postStall: true`.
- **Heat management against infrared missiles.** `IRSeeker` compares the accumulated flare dazzle with
  `IRTarget.intensity * (1 + aspect) / (range + background)`; `IRSource.intensity` is set by `TurbineEngine` /
  `JetNozzle` from current power/thrust (i.e. throttle). Throttling back to idle lowers the target's IR intensity,
  so flares outshine it and decoy the missile; the stock `EvadeModeIR` does the same (`throttle = 0`). The defence
  therefore idles the engine in a break against an IR missile (unless very slow), and masking on an IR threat runs
  at low power. Config: `[Tactics] HeatManagement`.
- **Never raise authority or the g limit while the stock AI is defending.** The stock radar evade (`EvadeModeRadar`)
  steers by velocity at `aimEffort = 1` with a waypoint 1000 m ahead on the beam: the autopilot's own protection is
  `num3 = min(speed / corner, 1)`, which shrinks `bankAllowed` to `Lerp(30, 180, num3^2)` and the terrain waypoint
  turn as speed falls. Pushing `effort` past 1 sets `num3 = 1` (full authority at any speed) and a raised g limit
  multiplies the fly-by-wire pitch target, so the jet holds max-rate pull with full bank, bleeds to below corner and
  stalls (the stock autopilot has no energy management once the evade is under way). `Api.Defending(a)` (missile
  alerts present or `aimVelocity` steering: evade, break-off, retreat to standoff) keeps the stock g limit and the
  stock effort. The limiter lift is also gated on `speed >= corner speed`, where the g limit - not the fly-by-wire's
  below-corner pitch clamp - is what limits the turn.

The live flight-test survey runner (spawn, park a camera, measure acceleration/turn/roll/slow pitch, write the store)
stays in Phase 6 tooling: the store format and estimator are fixed now so it can be added without touching flight.

## Phase 2 — survival (done; ridge bait deferred to Phase 3 post-stall)

Files:

- `Combat/Threat.cs` — sensing and terrain queries: nearest inbound missile (seeker type, launcher, closing, time to
  impact) from `MissileWarning.TryGetNearestIncoming`; the nearest hostile aircraft behind with a gun solution
  (from the side's `trackingDatabase`, behind us, pointing within a cone); `GroundY`, `Blocked`, `TryFindCover`
  (2–6 km, ±100°, terrain hides a 60 m hop), `TryFindRidge` (for the Phase 3 bait).
- `Combat/Defence.cs` — the defence state machine, driven every physics step from the `FilterInputs` postfix through
  `Controller.ApplyRates` (full stick authority, so safe-g and AoA/energy limits are the controller's):
  - **Notch** (skilled, radar-guided missile 2.2–10 s out, above 600 m): beam the missile (a SARH on its launcher's
    line), dive into ground clutter toward ~250 m, pull under the FBW AoA limit eased below corner speed, jam
    pods on the missile; hands over to the break under 2 s.
  - **Break** (any skilled pilot, within `2.2 + profile.BreakEarly - reactionLate` s and 0.4 s out): roll the lift
    vector onto the missile's beam and pull; low on energy (below 450 km/h, above 1.5 km) breaks down through the
    beam for speed; below 1 km never breaks toward the ground; 2.2 s or 15° past the beam then wings level.
  - **Jink** (gun defence, skilled): attacker behind inside 2.5 km pointing within 15°, after 0.3–0.6 s reaction:
    hard reversals every 0.8–1.5 s; when too slow (under 0.8 corner) a diving extension instead.
  - **Terrain masking** (skilled, no closer threat): threat = missile > 3 s out or pursuer behind inside 6 km
    pointing within 30°; searches cover every 2 s; steered by overriding the AI's evade destination through the
    `RunEvadeMode` postfix with terrain following at 60 m. Ends on threat gone, 25 s, or no cover.
  - **Countermeasures**: flares every 0.35 s against an IR missile inside 5 s; jamming pods fired on an incoming
    radar missile. (Self-protection `RadarJammer` is left to the stock countermeasure trigger.)
    **Home-on-jam awareness** (`Combat/Jamming.cs`, hook on `JammingPod.Fire`): a radar missile whose seeker has
    `homeOnJam` set (`ARHSeeker.homeOnJam`, e.g. AAM-36 Scimitar) turns on the jammer once the pod's energy passes
    its tolerance, so jamming it (or an aircraft carrying such missiles) is a mistake. The chance of making that
    mistake is `clamp(0.40 - 0.60 x (skill - 1.0), 0, 1)`: 40% at skill 1.0, 10% at 1.5, none at 2.0. Rolled once per
    pilot and target and held 20 s. Config: `[Tactics] HomeOnJamAwareness`. Against an IR
    missile the break also throttles back to idle (engine heat is the IR signature; config `HeatManagement`).
  - **Counter-missile shots** (`Api.Skilled`, `[Tactics] CounterMissiles`): anti-missile rating ≥ 0.2, missile 35°
    from the nose and 3–12 s out, threat/cost scoring (reference formula; 0.7 threat floor below skill 1.2, the
    last missile only at ≥ 0.85), per-missile engaged set, one every 2 s.
  - Skill gates: low-skill pilots leave missile defence to the stock AI; the reaction delay shrinks with skill.
  - Ground-rush pull-up (Controller) always wins: it aborts the run to recovery.
- Settings (`[Tactics]`): `Defence`, `Notch`, `GunDefence`, `TerrainMasking`, `CounterMissiles` (all on).
- Log lines: `<pilot>: Notch / Break / Jink (...)` at the start with reason, `break done after …`, `notch worked /
  handing to the break / timed out`, `jink done …`, `terrain masking from …`, `terrain masking ended … (why)`,
  `counter-missile shot …`.

Deferred: ridge bait (`Threat.TryFindRidge` ready) belongs with the Phase 3 bait/post-stall work.

Checks: log lines on every defensive manoeuvre and its outcome; no ground impact from a low break or notch; no
stall from a defensive turn (see the Phase 1 note on defence authority); before/after survival in scripted shots.

## Phase 3 — dueling and shots (done; vertical trap, pincer and the full post-stall set deferred)

Files:

- `Combat/Energy.cs` — `EnergyPicture`: energy height (`h + v^2/2g`), sustained-turn ratio, thrust-to-weight ratio;
  `OutTurns` / `OutTurned` / `OutClimbs` / `Outmatched`.
- `Combat/Fight.cs` — the air-to-air state machine, driven from the `FilterInputs` postfix through
  `Controller.ApplyRates` (after `Defence`, which pre-empts the stick while it has a run):
  - **Hunt**: pursue (lead pursuit with lead computing; lag pursuit when inside 400 m and closing fast; high/low
    yo-yo inside 2 km; one-circle vs two-circle merge choice from the energy picture and turn radii); pull limited
    by the profile's `HuntRateScale`, `EnergyFloor` (raised to 0.72 against a jet that out-turns us, lowered to 0.5
    against one we out-turn) and `HuntAoACap`; throttle 0.5 when closing fast inside 600 m, and cut to hold off when
    a gunless jet is too close; guns and snap missiles through `Shots.OnTarget`. Ends with an extend phase (run out,
    `Parthian` over the shoulder, until out past 3 km at 1.15 corner speed, max 10 s) for `ExtendAndReengage`
    profiles or a jet the target out-turns, then a pump back in (45 deg onto the target, max 12 s), else recovery
    (wings level, nose slightly down for speed, 0.4 s blend-out).
  - **Crank / drag / pump** (profiles with `JoustAverse`, 4.5-16 km bandit nose-on): 55 deg off its bearing with a
    long shot while cranking; drags (tail on, full power, a little lower) when inside `DragRange = min(0.6 x its
    longest AAM, 10 km)` with its nose still on us; pumps back in once the range opens 2 km, it turns away, or 12 s,
    then cranks again if still far. Cooldown 20 s.
  - **Bait** (called from the gun defence when low with a close pursuer and a ridge ahead): run at the ridge, pull
    up at the distance the available g needs (1.25 margin).
  - **Cobra** (defensive post-stall, skill >= `PostStallMinSkill`, default 1.05, and a `PostStallSuits` airframe,
    never departure-prone): a fighter on the tail inside 1.5 km aiming and closing 40 m/s+: idle-bleed to 520 km/h,
    snap the nose past 95 deg AoA, drop back; pursues the overshooting bandit for 3 s if it is in front.
  - **Kulbit** (offensive): a stock target 40-90 deg off the nose inside 3 km above 2.5 km with a missile ready;
    snap onto it and hold for the shot. The stock AI's `EjectionCheck` is held off during Cobra/Kulbit.
  - Post-stall code runs uncapped by the g limiter (`ApplyRates(..., postStall: true)`); everything else is capped.
- `Combat/Shots.cs` — shooting outside the stock attack modes, all through `WeaponManager` with the station's own
  readiness and fire interval and a friendly line-of-fire check (`Threat.FriendlyInLine`):
  - **Riposte** (every physics step, skill >= AdvancedSkill, not while the hunt is pursuing or retreating): nearest
    hostile aircraft within 8/12/16 deg of the nose (skill 1.0/1.2+), gun burst at 1.5 km and 3 deg, else one
    air-to-air missile inside `min(5 km, 0.7 x its range)`; one every 6/4/2.5 s by skill.
  - **Guns and snap missile on target**: lead-corrected nose within 10 deg and 1.5 km (3 deg inside 1 km), or 6 deg
    inside 1 km; snap missile inside 3 km and 16 deg, one per 2.5 s.
  - **Over-the-shoulder** (extending, cranking/dragging, retreating): radar-guided AAM only (seeker prefab
    `ARHSeeker`/`SARHSeeker`, `Threat.IsRadarMissile`) at a pursuer in the rear hemisphere 1.5 km to half the
    missile's range, one per 8 s.
  - While the mod flies the aircraft (`Fight.Flying` or `Retreat.IsRetreating`) the stock `UseMissiles` and
    `UseFixedGuns` are suppressed so a shot is not taken twice or outside the chosen tactic.
- `Combat/Retreat.cs` — Winchester (carries air-to-air weapons but no AAM left and no gun or under 10% rounds) or
  fuel under `RetreatFuel` (0.15): runs away from the nearest hostile at full power, climbing to a safe height,
  fires over-the-shoulder at a pursuer, and the stock landing-state switch is held off (`Pilot.SwitchState`).
- Air-defence saturation (`Combat/Salvo.cs`) as noted in Phase 2 and in `docs/DESIGN.md`.
- Settings (`[Tactics]`): `Fight`, `PostStall`, `PostStallMinSkill`, `ParthianShots`, `Retreat`, `RetreatFuel`,
  `Saturation`, `SaturationExtraMax`.
- Log lines: `<pilot>: Hunt / Crank / Bait / Cobra / Kulbit (...)` at the start, merge choice, yo-yo, extend, pump,
  drag, "hunt done ... fired N missile(s), M round(s)", riposte, snap shot, long shot, over-the-shoulder shot,
  "leaving the fight (why)", pull-up.

Deferred to later phases: the vertical energy trap (`OutClimbs` zoom), pincer with a group mate (needs Phase 4 group
data), the yaw-roll bell / J-turn (Herbst) / Kvochur bell and break-turn, and a dedicated jink decoy beyond the gun
defence. `EnergyPicture.OutClimbs` and `Threat.TryFindRidge` are already in place for them.

Checks: same-airframe duels against stock AI; joust runs (survival rate logged); no ejection mid-manoeuvre; no
breakups (Phase 1 governor); every manoeuvre logged at start and end with reason.

## Phase 4 — teamwork (done; pincer in the hunt; wingman target control for skilled pilots only)

Game data: mission-editor `SavedUnitGroup` -> runtime `UnitGroup` (`members`, `leaderID`, `TryGetLeader`,
`Formation` (`UnitFormation`: `formationShape`, `formationSpacing`), `looseFormation`, `unitGroupType`), read
through `Unit.TryGetUnitGroup`. Aircraft formations have no runtime offsets in the stock game
(`SetFormationShape_AircraftFormation` is empty), and aircraft are not `ICommandable` in 0.35, so the mod computes
the slots itself; the group's own formation shape and spacing are honoured when usable.

Files:

- `Team/Flight.cs` — flights from unit groups: aircraft members not detached, leader first, the rest ordered by
  persistent ID so every aircraft agrees on slots without communication; slot offsets by `FormationShape`
  (Offensive = line abreast, Box, Column = trail, Defensive = wide echelon) with a finger-four/vic/echelon fallback;
  spacing from the group (clamped 30-400 m, x1.6 if loose) else `FormationSpacing` (70 m). Holding state: starts on
  its own, breaks on lead lost, a missile warning, a member already fighting (defence/fight/retreat), a hostile
  closing or pointing at any member inside `FormationBreakRange` (12 km), or after `FormationMaxHold` (180 s). On a
  break, the lead's flat heading is remembered and each wingman gets a split direction for 3 s: 30 deg off that
  heading to its slot's side, stacked by slot. Logs `flight of N holding formation` and `broke formation (reason)`.
- `Team/Formation.cs` — the flying, through the mod's rate controller in the `FilterInputs` postfix:
  - Wingman slot keeping (takeover within 2.5 km of the slot, release beyond 3 km, lead pulling > 3.5 g, ground
    under 300 m): slot velocity (lead's velocity plus the slot's swing round the lead as it turns) plus a capped
    correction (25 m/s near the slot to 70 m/s far out), 30 m spacing from the rest of the flight, lead's throttle
    trimmed, bank-to-turn steering with AoA fade (no stall in formation) and idle + speed brake when overshooting.
  - Lead ingress: straight for the side's known position of its target at 90% cruise throttle, holding its entry
    height (climbing if under 600 m), banking at most 30 deg.
  - Break split for 3 s (a missile inside 2.5 km takes priority).
  - Deconfliction for flight mates, always on (even outside formation): a mate within 150 m predicted to reach a
    25 m miss inside 2.5 s (or inside 50 m and closing faster than 3 m/s) is turned away from toward vertical
    separation; logs `avoiding <mate> N m away, T s from collision`.
- `AIPilotCombatModes.RunAttackMode` / `ChooseCombatMode` prefixes: while the flight holds formation the stock
  combat AI is paused (no early shooting, no hard turns to attack); it resumes on the break.
- `Team/Wingmen.cs` — wingman autonomy after the break (skilled wingmen, or not holding, at most half the flight,
  the lead never leaves its fight, a two-ship stays together, 12 s rethink, 30 km leash, 75 s max, rejoins on
  "lead needs help"): peel off after a hostile pointing at a flight mate from behind inside 2.5 km (cover), or an
  unescorted support aircraft (no gun and no air-to-air missiles) within 20 km nobody is on yet. Bravery sets how
  readily a wingman goes. `Fight.TryHunt` pursues the split target first. Logs `splitting from <lead>: ...` and
  `rejoining <lead>'s flight (reason)`.
- `Combat/Fight.cs` pincer: while hunting the same target as a flight mate that is nearer to it, from beyond 1.5 km,
  swing out to the far flank until 1.5 km, so the target cannot turn into both.
- Settings (`[Teamwork]`): `Formation`, `FormationSpacing`, `FormationBreakRange`, `FormationMaxHold`, `Wingmen`.

Deferred: target selection for low-skill wingmen (only the mod's own hunt reads split targets), the stock AI's own
target choice, and echelon/route-level mission cooperation (Phase 5 escorts).

Checks: logged lines for holding, break with reason, slot entry, splits/rejoins and deconfliction; two- and
four-ship flights hold formation on the way in and break into a fight with no collisions.

## Phase 5 — mission profiles (done; helicopter profiles and per-profile standoff rules deferred)

Files:

- `Missions/Profiles.cs` — `MissionKind` (fighter, cap, sweep, intercept, escort, sead, strike, cas, antiship) and
  `MissionProfile` (kind, optional station `@x,y,alt[,radius]` in mission map coordinates, escort's protected
  aircraft). Assignment, first match wins:
  1. `BepInEx/config/NoPilotPlus/missions.txt` (created with a commented template on first run, re-read on change or
     mission load): a line `pattern = role [@x,y,alt[,radius]]`; pattern is a case-insensitive glob matched against
     the aircraft type name (`definition.unitName`), the unit's own `unitName` and its flight group's display name
     and unique name. Malformed lines are logged with the line number and skipped.
  2. Inference from the aircraft and its loadout: anti-radar missile -> SEAD; no air-to-air missile and bombs /
     anti-surface missiles -> Strike; air-to-surface weapons on a low anti-air role aircraft -> CAS; an air-to-air
     armed aircraft near a friendly support aircraft (no gun, no air-to-air missiles) within 12 km -> Escort (the
     support aircraft protected); otherwise Fighter. Logged once per aircraft: `Mission <type>: <kind> (source)`.
- `Missions/Orders.cs` — what the profile does on top of the stock AI (its release gates still decide firing):
  - **Target choice** (postfix on `AssessHQTargets`): every hostile in the side's tracking database that a loaded
    station can engage (stock `CombatAI.AnalyzeTarget`, so waiting targets and zero-opportunity targets are skipped)
    is scored `opportunity x (1 + threat) / range` as the stock does, times a profile weight: SEAD 4x emitting
    radar (`Radar.IsOperational`), 1.5x air defence; Anti-ship 4x ships; Strike 2x air defence, 1.5x ships and
    buildings, 1 + strategic priority otherwise; CAS 2.5x units within 1.5 km of friendly ground vehicles, 1.5x air
    defence; Intercept 4x aircraft; CAP 3x aircraft; Escort 4x aircraft within `EscortEngageRange` (15 km) of the
    protected aircraft. The stock pick stands whenever nothing scores; the chosen target, station, weapon info and
    tracking entry are written through `Api.SetTarget`.
  - **Steering** (postfix on `RunEvadeMode`, never during a missile warning): when the profile has no current target
    to fly to, the stock destination is replaced: **CAP** orbits its station (circle of `CapOrbitRadius`, 4 km) and
    only comes off the orbit for a target inside `CapEngageRange` (25 km); **Sweep/Intercept** fly toward the
    nearest hostile aircraft's known position, else their station, else the nearest mission objective; **Escort**
    flies trail 400 m behind and 150 m above the protected aircraft; **SEAD** flies toward the nearest emitting
    radar. Destination altitude is set from the station (`@x,y,alt`).
  - **Staying on station**: `Retreat`'s `Pilot.SwitchState` prefix now also blocks the stock landing switch for a
    skilled CAP/Sweep aircraft that still has fuel above `RetreatFuel` and ammunition (`MissionProfiles.KeepsStation`).
- Settings (`[Missions]`): `Enabled`, `CapOrbitRadius` (4000), `CapEngageRange` (25000), `EscortEngageRange` (15000).
- Note: aircraft are not `ICommandable` in 0.35 (no player move/attack order for aircraft groups), so there is no
  player-order override; the mission author's `missions.txt` is the override.

Deferred: helicopter combat profiles (`AIHeloCombatState`), a dedicated per-profile standoff/launch geometry for SEAD
against long-range SAMs beyond the stock threat avoidance, and package sequencing across a flight group (SEAD first,
then strikers) beyond each aircraft's own profile.

Checks: `Mission ...` log lines per aircraft with the source; CAP orbiting the station and engaging in range; SEAD
picking emitting radars; Strike/CAS/Anti-ship priorities visible in the chosen targets; Escort trailing the protected
aircraft; no landing while on CAP.

## Interop: NoCampaign commander (done)

`Interop.cs` discovers `NoCampaign.NoCampaignApi` by reflection (`IsFlight`, `TryGetTaskArea`, `TryGetFocusArea`;
soft dependency, delegates, fails open; `[Tactics] RespectExternalTasking` default on). Changes:

- `Missions/Orders.cs`: `AssessHQTargets` and `RunEvadeMode` postfixes skip commander flights; the `RunEvadeMode`
  steering only runs for `missions.txt` profiles (`MissionProfile.FromFile`), never inferred ones; profile target
  weighting x2 inside the faction focus area, x0.5 outside.
- `Combat/Fight.cs`: the hunt's fallback when the stock target is not an aircraft is `Threat.ImmediateThreat` (pointing
  at us inside 6 km, or behind inside 2.5 km) instead of `NearestHostile(4 km, 100 deg)`; `TryCrank` needs an
  air-to-air target for a tasked aircraft.
- `Combat/Retreat.cs`: a tasked flight only leaves on emergency fuel (half `RetreatFuel`), not Winchester;
  `MissionProfiles.KeepsStation` (landing-switch block) only for `missions.txt` profiles.
- `Combat/Shots.cs`: riposte missiles of a tasked aircraft on a ground task are limited to 2.5 km.
- `Team/Flight.cs` / `Flight/Patches.cs`: the formation breaks when a member has a target assigned; the hold prefix
  only pauses the stock attack AI while the target is null, so postfixes (the commander's area clamp among them) run
  whenever there is a target.
- Log: `NoCampaign commander detected: ...` once at first lookup.

NoCampaign side: `Source/Commander/NoCampaignApi.cs` (public, versioned, read-only: `CommanderActive`, `AnyFlight`,
`IsFlight`, `TryGetTaskArea`, `TryGetFocusArea`), `docs/INTEROP.md`, DECISIONS D-034.

## Phase 6 — polish and tooling (done; performance review and multiplayer check still to do in-game)

- `Diagnostics.cs` — `[Diagnostics]` config: `ProfileSlow` (per-segment timers in the per-step hook and the mission
  steering postfix, worst/total logged every 5 s, single slow calls over `SlowLogMs` logged at once) and a
  rate-limited `Warn` used by the per-step failure handlers. The whole per-step pipeline in `FilterInputsPostfix` is
  wrapped in one try/catch so a fault cannot throw out of a Harmony postfix every physics step (Harmony would log it
  every time, and BepInEx writes the log synchronously).
- `Flight/Survey.cs` — the flight-test survey runner, started either by the `[Survey] RunOnNextMission` config
  toggle (polled from `Plugin.Update`, so a toggle set in Configuration Manager after startup also starts; it
  auto-clears itself, verifies the file and saves the config before running; `Only`, `OutputFolder`, `NoQuit`
  settings) or from the command line with `-nppSurvey` (optional `-nppOnly "Name,Name"`, `-nppOut <dir>`,
  `-nppNoQuit`; command line wins over config). It shows the survey state in the game's message feed
  (`MessageUI.GameMessage`: active on mission load, airframes to measure, done/aborted) and logs it, waits for a
  single-player mission (`GameState.SinglePlayer` and `MissionManager.IsRunning`, logging the game state every
  10 s while waiting), parks the camera far above the map (`CameraBaseState` subclass), and for each
  installed fixed-wing airframe (no placeholder "?" definitions, no helicopters): spawns it via `Spawner.SpawnAircraft`
  under a unique name at 5 km in a clear test area chosen far from every mission unit, keeps it in the game's
  jointed physics (the `CheckPhysicsLod` prefix and a `SetSimplePhysics` prefix block both the LOD switch and the
  `CheckRadarAlt`/`SetLocalSim` path that merges a server AI aircraft into single-body physics), switches the mod
  and stock AI off for it (`Api.IsAi` excludes the subject; `AutopilotPlane.AutoAim`,
  `Pilot.Pilot_OnAeroInputsApplied`, pilot g damage and pilot state changes are held off), waits for ignition and
  for every engine's RPM ratio to reach 0.85 (turbines take seconds to spool; `TurbineEngine.GetThrust` is 0 by
  design; jets register in `Aircraft.engineStates`, propellers in `Aircraft.engines`, so both lists are read) and
  flies it with the mod's own rate controller. The turn trial's g cap is computed once at the tested corner speed
  (the airframe's own stock/FBW g limit, or 75% of the measured structural break g at that speed, whichever is
  lower) and stays fixed for the trial (`Survey.SafeG`); the throttle holds the corner speed; the turn is aborted
  if the measured joint load passes 90% of the break load (never silently eased) and has a hard AoA limiter. It is
  aborted on damage, departure, loss or nearby traffic and retried up to three times at a new safe point; the
  survey aborts without touching the store if the mission ends or spawning fails three times in a row:
  acceleration from the tested corner speed (clamped to 0.98x top speed), sustained and peak turn (sustained read
  from the last 3 s of a 9 s turn once the rate and speed have settled), turn bleed over that window, peak g
  (signed load along the cockpit up axis, from 1 s in), highest AoA, peak roll rate (3 s with the high-speed roll
  reduction bypassed) and low-speed pitch authority (only a runaway past 80 deg AoA aborts it: going past the AoA
  limit is the result being measured). Speed resets move every part's rigidbody together and clear the velocity
  history (no g spike). `Profiles.Plausible` rejects implausible trials before loading, fitting or saving (roll up
  to 600 deg/s, within the game's FBW range); `Profiles.SaveSurvey` writes nothing with no valid measurements, keeps
  an existing good store entry for a failed airframe, gives failed airframes their tactics from an estimate on a
  copy (so the CSV shows what the trial actually measured), and only with at least 7 valid measurements refits the
  estimator (from the reference defaults, outlier-trimmed, R²/sign gated, fit summary stored in the JSON) and the
  fleet thresholds (`-nppOnly` merges and keeps them), writes
  `BepInEx/config/NoPilotPlus/airframe-profiles.json` and a CSV (`airframe-survey.csv`, with status/attempts/test
  conditions/turn cap) plus `survey.log` in the output folder (`NoPilotPlus-survey` under the game root by
  default), re-checks the one-shot config switch after the run, and the game quits.
- `just survey [only]` — launches the game into Free Flight with the survey flags.
- `Profiles` (Phase 1) already loads the store: a surveyed airframe uses its measured numbers instead of the
  estimates, and anything not surveyed keeps working on the estimator.

Performance notes from the review: the mission-steering postfix on `RunEvadeMode` (runs every physics step for every
AI aircraft) now caches its steer point for 0.4 s instead of scanning the tracking database each step; riposte target
scans run at 5 Hz; flight-mate deconfliction reuses a list instead of allocating one per step; terrain-masking checks
are staggered across aircraft; flare ejector components are cached instead of re-fetched; the mission profile cache
uses an allocation-free loadout signature; `missions.txt` is stat-checked at most every 5 s; thrust-vectoring
detection inspects engine components only, not every MonoBehaviour on the prefab.

Still to do in-game: a performance pass with many aircraft (decisions are 1–2 Hz per aircraft; the survey is the
heaviest path and only runs on demand) and a multiplayer check with a stock client (all writes are behind
`Api.IsAi`, which requires `IsServer`).
