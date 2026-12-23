using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>What an AI aircraft is there to do.</summary>
    internal enum MissionKind
    {
        Auto,      // not decided yet
        Fighter,   // the stock hunt: whatever the HQ target database suggests
        Cap,       // hold the station, engage hostiles that come into range, return to station
        Sweep,     // fly the vector looking for fighters, engage on sight
        Intercept, // go for hostile aircraft at long range
        Escort,    // stay with the protected aircraft, engage threats to it
        Sead,      // go for emitting air-defence radars first
        Strike,    // objective attack: air defences then high-value targets
        Cas,       // ground fight work: what is fighting friendly troops, then air defences
        AntiShip,  // ships first
    }

    /// <summary>One aircraft's mission: the profile, an optional station (missions.txt) and the escort's protected aircraft.</summary>
    internal sealed class MissionProfile
    {
        internal MissionKind Kind;
        internal string Source = "inferred";
        internal bool FromFile;               // set by a missions.txt rule: the mission author assigned it, so it owns steering
        internal bool HasStation;
        internal GlobalPosition Station;      // map coordinates, as in the mission file
        internal float Altitude = -1f;        // m above the datum (y), or -1 if none given
        internal float Radius = -1f;          // m (Cap orbit / engage), or -1 for the setting
        internal Aircraft Escort;
    }

    /// <summary>
    /// Mission profiles and how an aircraft gets one. Sources, first match wins:
    /// 1. BepInEx/config/NoPilotPlus/missions.txt: a line "pattern = role [@x,y,alt[,radius]]", where pattern is a
    ///    case-insensitive glob (* and ?) matched against the aircraft type, the unit's name and its flight group's name.
    /// 2. Inference from what the aircraft is and carries (anti-radar weapon -> SEAD; bombs / anti-surface missiles and
    ///    no air-to-air missiles -> strike; ground-attack aircraft -> CAS; a fighter near friendly support aircraft ->
    ///    escort; otherwise the stock fighter).
    /// The profile is what the mission logic steers and shoots by; the stock release gates still decide when a
    /// weapon can fire. Server AI only.
    /// </summary>
    internal static class MissionProfiles
    {
        private sealed class Rule
        {
            public string Pattern;
            public Regex Regex;
            public MissionKind Kind;
            public bool HasStation;
            public GlobalPosition Station;
            public float Altitude = -1f;
            public float Radius = -1f;
            public string Text;
        }

        private sealed class Entry
        {
            public int Stations;
            public uint StationSum;
            public MissionProfile Profile;
        }

        private static readonly Dictionary<Aircraft, Entry> Cache = new Dictionary<Aircraft, Entry>();
        private static List<Rule> _rules;
        private static float _nextRulesCheck;
        private static DateTime _rulesStamp;
        private static readonly HashSet<string> Logged = new HashSet<string>();

        internal static string FilePath => Path.Combine(Paths.ConfigPath, "NoPilotPlus", "missions.txt");

        private const string Template = @"# No Pilot Plus mission profiles.
# One rule per line:  pattern = role [@x,y,alt[,radius]]
#   pattern : case-insensitive glob (* and ?) matched against the aircraft type, the unit's name or
#             its flight group's name
#   role    : fighter | cap | sweep | intercept | escort | sead | strike | cas | antiship
#   station : optional map coordinates (x, altitude y, z as shown in the mission file), radius in metres
# Examples:
#   *Gandiva*            = cap @ 12000,3000,-4000,5000
#   *Ifrit*              = sweep @ 8000,4000,2000
#   *Vagrant*            = sead
#   *Medusa*             = cas
#   *Darkreach*          = strike
#   *Centurion*          = antiship @ 20000,2000,0
#   *Compass*            = escort
";

        internal static void Reset()
        {
            Cache.Clear();
            Logged.Clear();
            _rules = null;
        }

        // ---- lookup ---------------------------------------------------------------------------------

        /// <summary>The mission profile for an AI aircraft (cached per airframe instance and loadout).</summary>
        internal static MissionProfile For(Aircraft a)
        {
            if (a == null || a.definition == null) return null;
            StationSig(a, out int stationCount, out uint stationSum);
            if (Cache.TryGetValue(a, out var e) && e.Stations == stationCount && e.StationSum == stationSum) return e.Profile;
            if (Cache.Count > 256) Api.Prune(Cache);
            var profile = Assign(a);
            Cache[a] = new Entry { Stations = stationCount, StationSum = stationSum, Profile = profile };
            if (profile != null && profile.Kind != MissionKind.Auto)
            {
                string key = profile.Kind + "|" + Name(a);
                if (Logged.Add(key))
                {
                    string station = profile.HasStation ? $", station ({profile.Station.x:0},{profile.Station.y:0},{profile.Station.z:0})" : "";
                    Plugin.Log.LogInfo($"Mission {Name(a)}: {profile.Kind} ({profile.Source}){station}{(profile.Escort != null ? $", escorting {Name(profile.Escort)}" : "")}.");
                }
            }
            return profile;
        }

        /// <summary>Cheap loadout signature (no allocation): number of stations and a hash of their weapon infos.</summary>
        private static void StationSig(Aircraft a, out int count, out uint sum)
        {
            count = 0;
            sum = 0;
            var stations = a.weaponStations;
            if (stations == null) return;
            for (int i = 0; i < stations.Count; i++)
            {
                var s = stations[i];
                if (s == null) continue;
                count++;
                sum = sum * 31 + (s.WeaponInfo != null ? (uint)s.WeaponInfo.GetInstanceID() : 0u) + (uint)(s.Cargo ? 1 : 0);
            }
        }

        private static MissionProfile Assign(Aircraft a)
        {
            foreach (var rule in Rules())
            {
                if (!Matches(rule, a)) continue;
                var p = new MissionProfile
                {
                    Kind = rule.Kind,
                    FromFile = true,
                    Source = "missions.txt: " + rule.Text,
                    HasStation = rule.HasStation,
                    Station = rule.Station,
                    Altitude = rule.Altitude,
                    Radius = rule.Radius,
                };
                if (rule.Kind == MissionKind.Escort) p.Escort = FindSupport(a);
                return p;
            }
            return Infer(a);
        }

        private static bool Matches(Rule rule, Aircraft a)
        {
            if (rule.Regex == null) return false;
            if (rule.Regex.IsMatch(SafeName(a.definition != null ? a.definition.unitName : null))) return true;
            if (rule.Regex.IsMatch(SafeName(a.unitName))) return true;
            try
            {
                if (a.TryGetUnitGroup(out var group) && group != null)
                {
                    if (rule.Regex.IsMatch(SafeName(group.displayName))) return true;
                    if (rule.Regex.IsMatch(SafeName(group.groupUniqueName))) return true;
                }
            }
            catch { /* group data optional */ }
            return false;
        }

        private static string SafeName(string s) => string.IsNullOrEmpty(s) ? "" : s;

        // ---- inference ------------------------------------------------------------------------------

        private static MissionProfile Infer(Aircraft a)
        {
            var p = new MissionProfile { Source = "inferred" };
            bool arm = false, aam = false, a2g = false, bombs = false;
            float antiAirRole = a.definition != null ? a.definition.roleIdentity.antiAir : 0f;
            if (a.weaponStations != null)
            {
                for (int i = 0; i < a.weaponStations.Count; i++)
                {
                    var s = a.weaponStations[i];
                    var info = s != null ? s.WeaponInfo : null;
                    if (info == null || s.Cargo) continue;
                    if (info.gun) continue;
                    if (Threat.IsAirToAirMissile(info)) aam = true;
                    if (info.missile && info.effectiveness.antiRadar >= 0.5f) arm = true;
                    if (info.bomb || info.glideBomb) { bombs = true; a2g = true; }
                    else if (info.missile && !Threat.IsAirToAirMissile(info) && info.effectiveness.antiSurface >= 0.5f) a2g = true;
                }
            }
            if (arm) { p.Kind = MissionKind.Sead; return p; }
            if (!aam && (bombs || a2g)) { p.Kind = MissionKind.Strike; return p; }
            if (a2g && antiAirRole < 0.25f) { p.Kind = MissionKind.Cas; return p; }
            if (aam)
            {
                var support = FindSupport(a);
                if (support != null) { p.Kind = MissionKind.Escort; p.Escort = support; return p; }
            }
            p.Kind = MissionKind.Fighter;
            return p;
        }

        /// <summary>A friendly aircraft with no air-to-air weapons (radar plane, transport, tanker) within 12 km, or a group mate of that kind.</summary>
        internal static Aircraft FindSupport(Aircraft a)
        {
            if (a == null || a.NetworkHQ == null) return null;
            Aircraft best = null;
            float bestDist = 12000f;
            var all = UnitRegistry.allAircraft;
            for (int i = 0; i < all.Count; i++)
            {
                var h = all[i];
                if (h == null || h == a || h.disabled || h.NetworkHQ != a.NetworkHQ || h.Player != null) continue;
                if (!Wingmen.IsSupport(h)) continue;
                float d = Vector3.Distance(h.transform.position, a.transform.position);
                if (d < bestDist) { best = h; bestDist = d; }
            }
            return best;
        }

        /// <summary>Station-based profiles stay on station instead of landing when nothing is in range.</summary>
        internal static bool KeepsStation(Aircraft a)
        {
            if (a == null) return false;
            var p = For(a);
            if (p == null) return false;
            if (!p.FromFile) return false; // only an author-assigned station keeps an aircraft from landing
            if (p.Kind != MissionKind.Cap && p.Kind != MissionKind.Sweep) return false;
            if (!Api.Skilled(a)) return false;
            float fuel = 1f;
            try { fuel = a.GetFuelLevel(); } catch { /* no tanks */ }
            return fuel > Settings.RetreatFuel.Value && HasAmmo(a);
        }

        internal static bool HasAmmo(Aircraft a)
        {
            if (a?.weaponStations == null) return false;
            int air = 0, rounds = 0, fullRounds = 0;
            bool any = false;
            for (int i = 0; i < a.weaponStations.Count; i++)
            {
                var s = a.weaponStations[i];
                var info = s?.WeaponInfo;
                if (info == null || s.Cargo) continue;
                any = true;
                if (info.gun) { rounds += s.Ammo; fullRounds += s.FullAmmo; }
                else air += s.Ammo;
            }
            if (!any) return false;
            if (air > 0) return true;
            return fullRounds > 0 && rounds > fullRounds * 0.1f;
        }

        // ---- missions.txt ---------------------------------------------------------------------------

        private static List<Rule> Rules()
        {
            if (_rules != null && Time.unscaledTime < _nextRulesCheck) return _rules;
            _nextRulesCheck = Time.unscaledTime + 5f;
            string path = FilePath;
            try
            {
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Paths.ConfigPath);
                    File.WriteAllText(path, Template);
                }
                var stamp = File.GetLastWriteTimeUtc(path);
                if (_rules != null && stamp == _rulesStamp) return _rules;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("missions.txt: " + ex.Message);
                return _rules ?? (_rules = new List<Rule>());
            }
            var list = new List<Rule>();
            try
            {
                _rulesStamp = File.GetLastWriteTimeUtc(path);
                int lineNo = 0;
                foreach (var raw in File.ReadAllLines(path))
                {
                    lineNo++;
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) { Warn(path, lineNo, "expected 'pattern = role'"); continue; }
                    string pattern = line.Substring(0, eq).Trim();
                    string rest = line.Substring(eq + 1).Trim();
                    string[] parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) { Warn(path, lineNo, "missing role"); continue; }
                    if (!TryParseKind(parts[0], out var kind)) { Warn(path, lineNo, $"unknown role '{parts[0]}'"); continue; }
                    var rule = new Rule { Pattern = pattern, Regex = Glob(pattern), Kind = kind, Text = line };
                    for (int i = 1; i < parts.Length; i++)
                    {
                        string tok = parts[i];
                        if (!tok.StartsWith("@")) { Warn(path, lineNo, $"unexpected '{tok}'"); continue; }
                        string[] nums = tok.Substring(1).Split(',');
                        if (nums.Length < 3 ||
                            !float.TryParse(nums[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x) ||
                            !float.TryParse(nums[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y) ||
                            !float.TryParse(nums[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
                        {
                            Warn(path, lineNo, $"bad station '{tok}' (want @x,y,alt[,radius])");
                            continue;
                        }
                        rule.HasStation = true;
                        rule.Station = new GlobalPosition(x, y, z);
                        rule.Altitude = y;
                        if (nums.Length >= 4 && float.TryParse(nums[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float r) && r > 0f) rule.Radius = r;
                    }
                    list.Add(rule);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("missions.txt: could not read " + path + ": " + ex.Message);
            }
            _rules = list;
            if (list.Count > 0) Plugin.Log.LogInfo($"missions.txt: {list.Count} rule(s) loaded.");
            return list;
        }

        private static void Warn(string path, int line, string message) =>
            Plugin.Log.LogWarning($"missions.txt line {line}: {message}");

        private static bool TryParseKind(string text, out MissionKind kind)
        {
            switch (text.Trim().ToLowerInvariant())
            {
                case "fighter": case "air": case "patrol": kind = MissionKind.Fighter; return true;
                case "cap": case "orbit": kind = MissionKind.Cap; return true;
                case "sweep": case "sweeper": kind = MissionKind.Sweep; return true;
                case "intercept": case "interceptor": kind = MissionKind.Intercept; return true;
                case "escort": case "cover": kind = MissionKind.Escort; return true;
                case "sead": case "wildweasel": case "wild-weasel": case "radar": kind = MissionKind.Sead; return true;
                case "strike": case "bomb": case "bomber": kind = MissionKind.Strike; return true;
                case "cas": case "closeair": case "ground": kind = MissionKind.Cas; return true;
                case "antiship": case "anti-ship": case "ship": kind = MissionKind.AntiShip; return true;
            }
            kind = MissionKind.Auto;
            return false;
        }

        private static Regex Glob(string pattern)
        {
            try
            {
                string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                return new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch { return null; }
        }

        private static string Name(Aircraft a)
        {
            try { return a.definition != null ? a.definition.unitName : a.name; }
            catch { return "aircraft"; }
        }
    }
}
