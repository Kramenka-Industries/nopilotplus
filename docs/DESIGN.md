# No Pilot Plus — design

An AI-pilot mod for **Nuclear Option**. It gives the stock AI pilots better flying, better tactics and the mission
profiles they lack. It adds no content of its own: no squadrons, no intro, no title cards, no HUD, no radio, no music.
Every pilot flies the aircraft it was given, with the weapons and countermeasures it was given, under the rules the
mission author set. All the flying tricks researched in the reference mod `NO-Aces-High` (MIT) are kept; the
encounter machinery and presentation around them are not.

The reference mod is a research base, not a dependency: behaviour is rebuilt here, and the parts that only made sense
for hand-authored ace squadrons (threat meter, spawner, tier system, loadout editor, liveries, voice, record mode) are
dropped.

## 1. What "grounded" means here

The mod reads the game's own sources of truth instead of inventing a parallel one:

| Grounding | Stock source | Used for |
|---|---|---|
| Pilot quality | `Aircraft.skill`, `Aircraft.bravery` (mission editor sliders) | Who flies which tactics; how early a missile is seen; how readily a wingman splits; whether a pilot presses an attack or drags for range |
| Flights | mission-editor `SavedUnitGroup` → runtime `UnitGroup` (leader, members) and `UnitFormation` (shape, spacing) | Section lead/wingman, formation flying, bracket, deconfliction, wingman autonomy |
| Mission intent | mission-editor `UnitGroup`, unit `UniqueName`, aircraft `roleIdentity` and loadout; optional `missions.txt` mapping | Which mission profile an aircraft flies |
| Orders | `UnitCommand.SetDestination` (player's group move/attack orders) | Station point, attack area, "move here" overrides the inferred station |
| Targets | `FactionHQ.trackingDatabase` / `CombatAI` results | Who to fight; the stock weapon-opportunity scoring still picks weapons |
| Airframe | live aircraft stats plus an optional measured survey file | Flight envelope, pull limits, fighting style |

Nothing is spawned, buffed or made free: no unlimited power, no always-on jammer, no extra flares or missiles. A pilot
that performs a Cobra or a counter-missile shot pays for it in speed or ammo like the player would.

**Authority.** AI pilots only exist on the server (`Aircraft.IsServer`). All sim-affecting writes are gated on that, so
a client running the mod against a server without it changes nothing. No UI, no network messages, no new persistent
state.

**Coexistence with a strategic commander (NoCampaign).** When NoCampaign's AI commander is installed, its
`NoCampaign.NoCampaignApi` is discovered once by reflection (`Interop.cs`, delegates, no boxing; soft dependency, any
failure reverts to no-commander behaviour; `[Tactics] RespectExternalTasking`, default on). The boundary:

- *Commander owns strategy*: which aircraft launch, with which loadout, to which area, against which class of target,
  when to retire. No Pilot Plus leaves a commander flight's target, steering, task area and retirement alone.
- *No Pilot Plus owns the tactics*: energy fighting, missile/gun defence, home-on-jam awareness, countermeasures,
  riposte, formation, wingman cover, saturation. These apply to every AI aircraft, commander flights included.
- *Targets inside the plan*: for aircraft the commander did not task, the profile target pick is weighted x2 inside
  the faction's focus area and x0.5 outside it, so the plan still steers what skilled AI go for.
- *Fights only when it is a fight*: when the assigned target is not an aircraft (a ground task, or none), the hunt
  only starts for an immediate threat (a hostile pointing at us inside 6 km, or close behind inside 2.5 km), never a
  bandit merely ahead; crank and offensive Kulbit need an air-to-air target; ripostes of a tasked aircraft on a ground
  task are self-defence only (2.5 km).
- *Retirement*: a tasked flight is retired by the commander; No Pilot Plus only leaves on emergency fuel
  (half `RetreatFuel`), never on Winchester. The landing-switch block only applies to `missions.txt` station profiles.
- *No skipped postfixes*: the formation hold only pauses the stock attack AI while the flight has no target; on target
  assignment the formation breaks and every postfix on `RunAttackMode`/`ChooseCombatMode` runs.
- `missions.txt` remains the mission author's override for non-commander AI; commander flights ignore it for targets
  and steering.

## 2. What is carried over from NO-Aces-High

Behaviour to re-implement (research and coefficients from its `AI-NOTES.md`):

1. **Airframe profiles.** Every fixed-wing and rotary airframe gets a profile from its live numbers (mass, wing area,
   thrust, corner/top speed, fly-by-wire AoA/g/roll limits, thrust vectoring, relaxed-stability canards, guns, longest
   air-to-air missile). Measured by the survey tool where run; estimated from the fitted coefficients otherwise.
   Styles: striker, turn, interceptor, heavy, energy, balanced; AoA cap, energy floor, extend-after-pass, break timing,
   post-stall suitability, departure-proneness.
2. **Body-rate flight controller.** Control-surface override after fly-by-wire (`ApplyRates`), AoA-governed pulls,
   load-factor feed-forward, and a **stress governor**: estimated joint break g from live joint load / break force,
   capped at `SafeG`, easing when a joint is already loaded, and a ground-rush pull-out computed from dive angle and
   height. No ace (or stock AI) tears its own wings off, in either physics mode.
3. **Survival.** Missile defence as a real set: break (IR and radar variants, with low-altitude variants), notch/beam
   against radar seekers with AoA-limited pull and speed management, dive to clutter, terrain masking and valley
   running, ridge bait, jammer discipline (including avoiding home-on-jam seekers), flare discipline, gun defence
   against a trailing attacker, and counter-missile shots (only weapons the game rates anti-missile, scored threat
   vs cost).
4. **Dueling.** Energy picture (energy height, sustained turn ratio, thrust-to-weight ratio) driving the choice:
   commit to the turning fight, extend and re-engage, take it vertical (energy trap), or disengage; hunt state machine
   (approach, merge, fight, extend, re-attack); crank against joust-averse airframes; drag-and-pump against longer-
   ranged bandits; guns-lead attacks, snap shots, riposte shots (hostile nose-on at any moment), over-the-shoulder
   radar shots while extending; post-stall set (Cobra, Kulbit, J-turn, bell, break-turn); bait. Every shot obeys the
   stock weapon's own release gates; line-of-fire checks keep friendlies out. Against air defences, skilled pilots
   saturate: more missiles in the air at once (the expected kill count plus what the target's own interceptors can
   fire during the flight time, capped) than the defence can stop, each pilot adding a shot when the side's tracking
   count is short of that.
5. **Going dark / EMCON.** Radars and jammers toggled between ingress and engagement based on whether the side can
   already see the flight (sensor detection, radar locator, radar coverage), not a script.
6. **Teamwork.** Formation flying that actually holds a slot (velocity feed-forward plus correction, lead's bank,
   AoA compensation, spacing), bracket on the way in, wingman autonomy after the break (most urgent threat, the
   target's own wingmen, unescorted support aircraft; capped at half the flight; leash and recall), and collision
   deconfliction/formation splits that keep the flight apart.
7. **Ground and ship attack.** CAS around the fight, strike on objectives, SEAD against emitting air-defence radars,
   escorts guarding attackers; target *weighing* on top of the stock weapon selection.
8. **Retreat.** Winchester or low fuel ends the fight and runs for home (without touching the game's landing states).

Dropped from the reference mod: encounters and threat meter, spawning and safe spawn points, ace squadrons and files,
tiers as a hand-set difficulty, emblems/liveries/naming, intro director/cameras/title cards, HUD gauge/health bars/
layout editor, music/voice/chatter, stats/medals/SquadronDown, rivals/replacements, loadout editor, record mode,
and the settings-window UI (BepInEx config file instead; Configuration Manager shows it for free).

## 3. New: mission profiles

The stock AI has one combat state and no notion of a mission; every aircraft is an independent attacker pointed at
whatever the HQ database suggests. The mod adds deliberate mission profiles, flown with the stock targets and
weapons:

| Profile | What it does |
|---|---|
| **Fighter / Intercept** | Scramble or patrol toward the raid, detect and sort, engage, extend/re-attack |
| **CAP** | Loiter on station at altitude, engage anything that comes in, return to station (or next order) |
| **Fighter sweep** | Go looking for fighters ahead of a package; clear the way; engage on sight |
| **Escort** | Stay with the protected aircraft, engage threats to it, reform after the fight |
| **SEAD** | Find emitting air-defence radars, anti-radiation shots, jammer use, standoff outside the ring |
| **Strike** | Objective attack: pop-up/toss/loft/ripple release patterns, target order (air defences on the way first, then high value), egress |
| **CAS** | Work the ground fight near a point: guns/rockets/short missiles, priority to what is fighting friendly troops and to air defences |
| **Anti-ship** | Ship attack: standoff missile runs or mast-height runs, sorted by ship value/threat |
| **Helicopter attack / utility** | Their own low, terrain-following approach, pop-up to line of sight, retreat on threats |
| **Transport escort / escorting utility** | Fighters covering transport and support aircraft (as Escort) |

How a profile is chosen, first match wins:

1. **Config file** `BepInEx/config/NoPilotPlus/missions.txt` — a mission author's override:
   `name-or-group = role` (glob on the mission-editor `UniqueName`, the unit group name or the aircraft type), with an
   optional station `role@x,y,alt` in mission coordinates. No UI, no shared mission edits.
2. **The player's orders** — a `UnitCommand` destination set on the aircraft's group or the aircraft itself is
   respected as the station/attack point; the profile determines *how*, not *where the player said to go*.
3. **Inference from the game's own data** — anti-radiation weapon → SEAD; bombs/anti-ship missiles and few real
   air-to-air missiles → Strike / Anti-ship; guns/rockets and a light attacker → CAS; a transport/AWACS/bomber group
   with fighters in it → Escort; otherwise Fighter, becoming CAP when a group holds a station or Intercept when
   the HQ has identified a raid.

Profiles share the same underlying pieces (flight controller, defence, dueling, teamwork) and only decide where to
fly, what to look for and when to shoot; no profile is airframe-specific.

## 4. Architecture

One project, Simcity-style (no tooling beyond `just build/install/inspect`), C# 11 / .NET Standard 2.1, BepInEx 5 +
Harmony. Everything in `Assembly-CSharp` is reached through one adapter so a game update breaks one place.

```
Plugin.cs                 entry point, config, safe patch registry (each feature independently disable-able)
Config.cs                 ConfigEntry definitions: master switch, skill threshold, per-feature toggles, tunables
Api.cs                    cached FieldRefs/methods for game types (AIPilotCombatModes, AutopilotPlane,
                          ControlsFilter.FlyByWire, WeaponManager, Aircraft, UnitGroup, FactionHQ, terrain) + capability flags
Patches/                  Harmony entry points, each small and defensive:
                          AIPilotCombatModes.FixedUpdateState/UpdateState/ChooseCombatMode/RunAttackMode/RunEvadeMode/
                          UseMissiles/FlyToTarget, AutopilotPlane.AutoAim, Aircraft.FilterInputs,
                          ControlsFilter.FlyByWire.Filter, WeaponManager.Fire/FireGuns, UnitGroup/UnitCommand
Flight/                   Controller.cs (rate commands), SafeG.cs (joint stress/governor), Profile.cs (AirframeProfile,
                          estimator, survey store), Survey.cs (dev measurement run)
Combat/                   Energy.cs, Bfm.cs (hunt/extend/crank/drag/vertical/ridge bait), PostStall.cs,
                          Defence.cs (break/notch/masking/countermeasures/counter-missile/guns defence),
                          Shots.cs (snap/riposte/Parthian/guns), Emcon.cs
Team/                     Flight.cs (UnitGroup adapter: lead/wingman/slots), Formation.cs, Deconflict.cs, Wingmen.cs
Missions/                 Mission.cs (enum, assignment, missions.txt), Intercept.cs, Cap.cs, Escort.cs, Sweep.cs,
                          Sead.cs, Strike.cs, Cas.cs, AntiShip.cs, HeloAttack.cs
Diagnostics.cs            log lines, counters, optional trace switches (-nppTrace etc.)
tools/AssemblyInspector/  reads the installed game assembly with Mono.Cecil (no game run needed)
```

Design rules:

- **One hook, one feature.** `Plugin.Patch` applies each patch separately; a missing target logs and disables that
  feature only. No feature throws into the game loop.
- **Server only, cache everything.** Decisions at 1–2 Hz per aircraft, controller at physics rate for aircraft that
  are actually under the mod's control. No per-frame scans of the whole scene; work from existing tracking
  databases/missile-warning events.
- **Skill gates features, not missions.** Default mission-editor skill is 1.0: pilots at or above `AdvancedSkill`
  (0.8) fly the full set; lower-skill pilots get better basics (pull limits, breaks, formation, energy sense) so the
  mission's difficulty slider still means something. Bravery scales how hard a pilot presses (crank vs drag, bait,
  splitting with wingmen, post-stall frequency).
- **Measured beats estimated.** `just run` with `-nppSurvey` flies every installed airframe (vanilla and modded)
  through level acceleration, sustained turn, roll and low-speed pitch and writes
  `BepInEx/config/NoPilotPlus/airframe-profiles.json`. The estimator fits the survey; the store is optional and
  refreshable with a filtered survey after adding aircraft mods.

## 5. Implementation plan

The detailed per-phase notes, files and checks are in [PHASES.md](PHASES.md); the game members each phase touches
are in [GAME-API.md](GAME-API.md). Summary and status:

**Phase 0 — scaffold (done).** Git, `justfile`, csproj, assembly inspector, minimal compiling plugin.

**Phase 1 — flight control and airframes (done).**
`Api.cs` accessors and capability flags; hook `Aircraft.FilterInputs`; body-rate controller; SafeG/joint stress
governor; ground-rush pull-out; airframe profile estimator + measured-store loader; profile-driven pull limits and
energy floor for every server AI aircraft. Verification: build; in-game profile/structure log lines and no wing
losses (live test pending).

**Phase 2 — survival (done).**
Missile-warning reaction using existing events, break/notch/beam/dive-to-clutter, terrain masking and valley running,
flare/jammer discipline, counter-missile shots, gun defence.

**Phase 3 — dueling and shots (done).**
Energy picture and style choice, hunt state machine, extend/re-engage, vertical fight, crank/drag-and-pump, snap
shots, ripostes, over-the-shoulder shots, post-stall set, winchester/fuel retreat.

**Phase 4 — teamwork (done).**
Read `UnitGroup`/`UnitFormation`; lead/wingman control, formation flying, bracket, deconfliction and splits, wingman
target autonomy, rejoin/recall.

**Phase 5 — mission profiles (done).**
Assignment and `missions.txt`; Intercept, CAP, Sweep, Escort, SEAD, Strike, CAS, Anti-Ship, helicopter attack;
player `UnitCommand` respect.

**Phase 6 — polish and tooling (survey runner done).**
Live `-nppSurvey` flight-test runner and shipped vanilla survey data, performance pass, multiplayer server/no-mod
client check, compatibility check with aircraft mods.

## 6. Risks and watch-outs

- **Joints break.** In complex physics a joint snaps before the FBW g limit (varies per airframe, weakens with part
  damage). The stress governor is mandatory before any pull past stock limits; log every breakup (`Breakup:` lines)
  and treat one as a bug.
- **Physics LOD.** The game switches between jointed and single-body physics by camera distance. Avoid control
  changes timed to mode switches; never assume a value read in one mode holds in the other.
- **Private game state.** `AIPilotCombatModes` fields are private and may change. All access through `Api.cs`;
  every feature degrades independently.
- **Performance and MP.** Server-only writes, low-rate decision ticks, no allocations in hot paths. Aircraft AI is
  simulated server-side; a mod client must stay a no-op.
- **Difficulty presets.** Mission authors set `skill`/`bravery`; the defaults must not make stock missions
  unwinnable. `AdvancedSkill` and per-feature toggles exist so a mission can be kept fair.
- **Terrain/clutter internals.** Masking and clutter diving depend on the game's seeker and line-of-sight behaviour;
  verify each with probes (terrain raycast, `TargetCalc.LineOfSight`) rather than assuming the reference numbers hold
  for every map.
- **Aircraft mods.** Everything is derived from live stats and measured where possible, never by aircraft name; a
  modded jet that departs (relaxed-stability canards) is detected by survey or by the presence of the stability
  controller and flown inside its envelope.
- **Missions and orders.** A player's command must win: if the player tells a group to go somewhere, mission logic
  may not fight it.
- **A strategic commander mod (NoCampaign).** It hooks the same AI target and steering methods; the interop contract
  above (plus NoCampaign's own `Priority.Last` postfixes as a safety net) keeps its plan authoritative for its flights
  and its focus bias effective for other skilled AI.
