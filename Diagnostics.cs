using System.Diagnostics;
using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Lightweight timing and failure logging for finding stalls. [Diagnostics] ProfileSlow turns on per-segment
    /// timers in the per-step hooks; every 5 s a summary of the worst and total times of each segment is logged.
    /// Warn() logs a repeated failure at most once per 10 s per key so a fault cannot flood LogOutput.log (which is
    /// written synchronously and would itself stall the game).
    /// </summary>
    internal static class Diagnostics
    {
        internal static ConfigEntry<bool> ProfileSlow;
        internal static ConfigEntry<float> SlowLogMs;

        private static readonly Dictionary<string, double> MaxMs = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> TotalMs = new Dictionary<string, double>();
        private static readonly Dictionary<string, float> WarnTimes = new Dictionary<string, float>();
        private static float _nextReport;

        internal static void Bind(ConfigFile file)
        {
            ProfileSlow = file.Bind("Diagnostics", "ProfileSlow", false,
                "Time each per-step AI segment and log the worst and total milliseconds every 5 s (for finding stalls).");
            SlowLogMs = file.Bind("Diagnostics", "SlowLogMs", 5f,
                "A single segment taking longer than this many milliseconds is logged as soon as it returns.");
        }

        internal static void Reset()
        {
            MaxMs.Clear();
            TotalMs.Clear();
            WarnTimes.Clear();
            _nextReport = 0f;
        }

        /// <summary>Starts a timing scope, or returns 0 when profiling is off.</summary>
        internal static long Begin() => ProfileSlow != null && ProfileSlow.Value ? Stopwatch.GetTimestamp() : 0L;

        internal static void End(string what, long start)
        {
            if (start == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            MaxMs.TryGetValue(what, out double max);
            if (ms > max) MaxMs[what] = ms;
            TotalMs.TryGetValue(what, out double total);
            TotalMs[what] = total + ms;
            if (ms >= (SlowLogMs != null ? SlowLogMs.Value : 5f))
                Plugin.Log.LogInfo($"[profile] {what} took {ms:0.0} ms in one call.");
            float now = Time.unscaledTime;
            if (now < _nextReport) return;
            _nextReport = now + 5f;
            if (MaxMs.Count == 0) return;
            var sb = new StringBuilder("[profile] last 5 s:");
            foreach (var kv in MaxMs)
            {
                TotalMs.TryGetValue(kv.Key, out double t);
                sb.Append($" {kv.Key} max {kv.Value:0.0} ms / total {t:0} ms;");
            }
            Plugin.Log.LogInfo(sb.ToString());
            MaxMs.Clear();
            TotalMs.Clear();
        }

        /// <summary>Logs a failure at most once per 10 s per key.</summary>
        internal static void Warn(string key, string message)
        {
            float now = Time.unscaledTime;
            if (WarnTimes.TryGetValue(key, out float last) && now - last < 10f) return;
            WarnTimes[key] = now;
            Plugin.Log.LogWarning(message);
        }
    }
}
