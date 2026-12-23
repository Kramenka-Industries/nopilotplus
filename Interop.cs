using System;
using System.Reflection;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Soft interop with NoCampaign's AI commander (NoCampaign.NoCampaignApi). The commander owns strategy — which
    /// aircraft launch, to which area, against which class of target, when to retire — and No Pilot Plus owns the
    /// flying and fighting. When the API is present (and [Tactics] RespectExternalTasking is on):
    /// - a commander flight keeps its task target, its steering and its retirement (our mission profiles do not
    ///   replace its target or steer it, our hunt only falls back to a fight for a direct threat, no crank or
    ///   offensive post-stall against something other than its target, retreat only on emergency fuel);
    /// - an aircraft the commander did not task gets its profile target weighted towards the faction's focus area
    ///   (x2 inside, x0.5 outside) so the plan still steers what skilled AI go for.
    /// Discovered once by reflection (delegates, no boxing); anything missing or failing leaves the mod behaving as
    /// it does without the commander.
    /// </summary>
    internal static class Interop
    {
        private delegate bool IsFlightFn(Aircraft aircraft);

        private delegate bool TryGetAreaFn(Aircraft aircraft, out GlobalPosition centre, out float radius);

        private delegate bool TryGetFocusFn(Unit unit, out GlobalPosition centre, out float radius);

        private static bool _resolved;
        private static IsFlightFn _isFlight;
        private static TryGetAreaFn _tryGetTaskArea;
        private static TryGetFocusFn _tryGetFocusArea;
        private static bool _logged;

        /// <summary>Forget the cached delegates (a mission change, or a mod reload).</summary>
        internal static void Reset()
        {
            _resolved = false;
            _isFlight = null;
            _tryGetTaskArea = null;
            _tryGetFocusArea = null;
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                Type api = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        api = asm.GetType("NoCampaign.NoCampaignApi", false);
                        if (api != null) break;
                    }
                    catch { /* keep looking */ }
                }
                if (api == null) return;
                var isFlight = api.GetMethod("IsFlight", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Aircraft) }, null);
                var taskArea = api.GetMethod("TryGetTaskArea", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(Aircraft), typeof(GlobalPosition).MakeByRefType(), typeof(float).MakeByRefType() }, null);
                var focusArea = api.GetMethod("TryGetFocusArea", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(Unit), typeof(GlobalPosition).MakeByRefType(), typeof(float).MakeByRefType() }, null);
                if (isFlight != null) _isFlight = (IsFlightFn)Delegate.CreateDelegate(typeof(IsFlightFn), isFlight, false);
                if (taskArea != null) _tryGetTaskArea = (TryGetAreaFn)Delegate.CreateDelegate(typeof(TryGetAreaFn), taskArea, false);
                if (focusArea != null) _tryGetFocusArea = (TryGetFocusFn)Delegate.CreateDelegate(typeof(TryGetFocusFn), focusArea, false);
                if (!_logged)
                {
                    _logged = true;
                    Plugin.Log.LogInfo(_isFlight != null
                        ? "NoCampaign commander detected: its flights keep their task, target, steering and retirement; focus area steers other profile picks."
                        : "NoCampaign present but its API is missing the needed members; behaving as without it.");
                }
            }
            catch (Exception ex)
            {
                if (!_logged)
                {
                    _logged = true;
                    Plugin.Log.LogWarning("NoCampaign API lookup failed; behaving as without it: " + ex.Message);
                }
            }
        }

        /// <summary>True when this aircraft is a NoCampaign commander flight and we should defer to its tasking.</summary>
        internal static bool IsTasked(Aircraft a)
        {
            if (a == null || !Settings.RespectExternalTasking.Value) return false;
            Resolve();
            if (_isFlight == null) return false;
            try { return _isFlight(a); }
            catch { return false; }
        }

        /// <summary>The area a commander flight is working in (m, GlobalPosition centre and radius).</summary>
        internal static bool TryGetTaskArea(Aircraft a, out GlobalPosition centre, out float radius)
        {
            centre = default;
            radius = 0f;
            if (a == null || !Settings.RespectExternalTasking.Value) return false;
            Resolve();
            if (_tryGetTaskArea == null) return false;
            try { return _tryGetTaskArea(a, out centre, out radius) && radius > 0f; }
            catch { return false; }
        }

        /// <summary>The faction's focus area for this aircraft's side (GlobalPosition centre, radius), if the commander has one.</summary>
        internal static bool TryGetFocusArea(Aircraft a, out Vector3 centreLocal, out float radius)
        {
            centreLocal = default;
            radius = 0f;
            if (a == null || !Settings.RespectExternalTasking.Value) return false;
            Resolve();
            if (_tryGetFocusArea == null) return false;
            try
            {
                if (!_tryGetFocusArea(a, out var centre, out radius) || radius <= 0f) return false;
                centreLocal = new Vector3(centre.x, centre.y, centre.z) + Datum.originPosition;
                return true;
            }
            catch { return false; }
        }
    }
}
