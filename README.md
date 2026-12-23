# No Pilot Plus

A BepInEx 5 mod for **Nuclear Option** that gives AI pilots better tactics and more mission profiles, without adding
any content of its own: no squadrons, no intros, no HUD, no radio, no music. It hooks the stock AI on the server only
and flies the aircraft the mission already gave them, with the weapons and countermeasures they already carry.

Pilot quality comes from the mission editor's `skill` and `bravery` sliders; flights come from the mission editor's
unit groups and formations; player group orders are respected. The rest is airframe-derived tactics: energy fighting,
missile defence (break, notch, terrain masking, countermeasures, counter-missile shots), guns and missile shots
(riposte, over-the-shoulder, snap), post-stall manoeuvres for airframes that can, formation flying and wingman
autonomy, and the mission profiles the stock AI lacks (intercept, CAP, escort, sweep, SEAD, strike, CAS, anti-ship,
helicopter attack).

See [docs/DESIGN.md](docs/DESIGN.md) for the design and what is taken from the reference mod NO Aces High (MIT) and
what is not, [docs/PHASES.md](docs/PHASES.md) for the per-phase implementation notes and status, and
[docs/GAME-API.md](docs/GAME-API.md) for the game members the mod hooks.

## Build and install

Run `just build` or `just install`. The latter copies `bin/NoPilotPlus.dll` into the game's `BepInEx/plugins/`
directory (not while the game is running). Restart the game after installation. Set
`NUCLEAR_OPTION_GAME='/path/to/Nuclear Option'` for a nondefault installation; the default is the Steam
`debian-installation` library. The plugin targets .NET Standard 2.1 and requires the installed game assemblies to
build.

Use `just inspect AIPilotCombatModes` to inspect the installed game assembly; see the
[inspector guide](tools/AssemblyInspector/README.md).

The plugin's settings live in `BepInEx/config/ki.nopilotplus.cfg` (also visible in BepInEx Configuration Manager).

## Flight-test survey (optional)

Every airframe's handling numbers (sustained turn, acceleration, roll, low-speed pitch) are estimated from its static
stats by default. To measure them instead, tick **`[Survey] RunOnNextMission`** in
`BepInEx/config/ki.nopilotplus.cfg` (or Configuration Manager's F1 page) and load any single-player mission: the
survey runs, writes `BepInEx/config/NoPilotPlus/airframe-profiles.json`, switches itself off and quits the game. The
`Only` option (comma list of name fragments) limits it to matching aircraft and merges into the existing file, `Out`
picks the log folder and `NoQuit` leaves the game running.

The same survey can be started from the command line for scripted runs: `just survey` (or the game with `-nppSurvey`,
`-nppOnly "Name,Name"`, `-nppOut <dir>`, `-nppNoQuit`). A full survey refits the estimate for unsurveyed aircraft; a
filtered one only merges its aircraft. The log and a CSV land in `NoPilotPlus-survey/` under the game folder by
default.

## Performance / diagnostics

`[Diagnostics] ProfileSlow = true` in the config times each per-step AI segment (escalation, defence, fight,
formation, controller, mission steering) and logs the worst and total milliseconds every 5 s as `[profile] ...` lines,
plus any single segment over `SlowLogMs` (default 5 ms) as it happens. Use it if the game hangs or stutters: the log
shows whether a stall comes from the mod and which segment. Repeated internal errors are logged at most once every
10 s per aircraft so a fault cannot flood the log.

## Coexistence

With **NO Dynamic Campaign** (NoCampaign) installed, its AI commander owns strategy (its flights keep their task
target, area and retirement) and this mod flies the tactics for every AI aircraft, with target picks of other skilled
AI weighted towards the commander's focus area. See [docs/DESIGN.md](docs/DESIGN.md) ("Coexistence") and NoCampaign's
`docs/INTEROP.md`.

## Mission profiles

AI aircraft are given a mission profile: `cap`, `sweep`, `intercept`, `escort`, `sead`, `strike`, `cas` or `antiship`
(otherwise a plain `fighter`). Assign one in `BepInEx/config/NoPilotPlus/missions.txt` (created with a template on
first run):

    # pattern = role [@x,y,alt[,radius]]
    *Gandiva*  = cap @ 12000,3000,-4000,5000
    *Vagrant*  = sead
    *Medusa*   = cas
    *Darkreach* = strike

The pattern is a case-insensitive glob (`*`, `?`) matched against the aircraft type, the unit's name or its flight
group's name. The station is in the mission file's map coordinates (x, altitude y, z) and the radius in metres.
Anything not matched is inferred from what the aircraft carries (anti-radar missiles -> SEAD, bombs or anti-surface
missiles with no air-to-air missiles -> strike, ground-attack aircraft -> CAS, a fighter near support aircraft ->
escort, otherwise the stock fighter).
