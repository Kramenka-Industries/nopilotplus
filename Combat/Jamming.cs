using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace NoPilotPlus
{
    /// <summary>
    /// Home-on-jam awareness. A radar missile whose seeker can home on jamming (the stock ARHSeeker's homeOnJam
    /// switch, as on the AAM-36 Scimitar) turns on the jammer as soon as the pod's energy accumulates past its
    /// tolerance: jamming it feeds it a lock (and jamming the aircraft that carries such missiles gives them the
    /// same). A pilot who knows the threat does not jam it; the chance of making that mistake falls with skill
    /// (40% at skill 1.0, 10% at 1.5, none at 2.0). The decision is rolled once per aircraft and jam target and
    /// held for 20 s, so it does not flicker frame to frame. Only server AI pilots are affected; the player and
    /// stock clients are untouched.
    /// </summary>
    internal static class Jamming
    {
        private sealed class Decision
        {
            public Unit Target;
            public float Until;
            public bool JamAnyway;
        }

        private const float Hold = 20f; // s a wrong/right decision stands for the same target

        private static readonly Dictionary<Aircraft, Decision> Decisions = new Dictionary<Aircraft, Decision>();
        private static readonly Dictionary<GameObject, bool> PrefabCache = new Dictionary<GameObject, bool>();
        private static readonly Dictionary<Type, FieldInfo> FieldCache = new Dictionary<Type, FieldInfo>();

        internal static void Reset()
        {
            Decisions.Clear();
            PrefabCache.Clear();
        }

        internal static void Apply(Harmony harmony)
        {
            Plugin.Patch("jammer: no jamming home-on-jam seekers",
                AccessTools.Method(typeof(JammingPod), nameof(JammingPod.Fire)),
                prefix: nameof(FirePrefix), owner: typeof(Jamming));
        }

        /// <summary>Chance a pilot wrongly jams a home-on-jam seeker: 0.40 at skill 1.0, 0.10 at 1.5, 0 at 2.0.</summary>
        internal static float WrongChance(Aircraft a) => Mathf.Clamp(0.40f - 0.60f * (Api.Skill(a) - 1f), 0f, 1f);

        /// <summary>
        /// True when jamming this unit feeds a home-on-jam seeker: an incoming missile whose seeker has
        /// <c>homeOnJam</c> set, or an aircraft carrying radar missiles that do.
        /// </summary>
        internal static bool HomesOnJam(Unit target)
        {
            try
            {
                if (target is Missile m)
                {
                    var seeker = m.GetComponent<MissileSeeker>();
                    return seeker != null && SeekerHomesOnJam(seeker);
                }
                if (target is Aircraft a && a.weaponStations != null)
                {
                    for (int i = 0; i < a.weaponStations.Count; i++)
                    {
                        var station = a.weaponStations[i];
                        if (station == null) continue;
                        var weapons = station.Weapons;
                        if (weapons == null) continue;
                        for (int j = 0; j < weapons.Count; j++)
                        {
                            var info = weapons[j] != null ? weapons[j].info : null;
                            var prefab = info != null ? info.weaponPrefab : null;
                            if (prefab != null && PrefabHomesOnJam(prefab)) return true;
                        }
                    }
                }
            }
            catch { /* unknown data: assume safe */ }
            return false;
        }

        private static bool SeekerHomesOnJam(MissileSeeker seeker)
        {
            if (seeker == null) return false;
            var type = seeker.GetType();
            if (!FieldCache.TryGetValue(type, out var field))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                field = type.GetField("homeOnJam", flags);
                if (field != null && field.FieldType != typeof(bool)) field = null;
                FieldCache[type] = field;
            }
            if (field == null) return false;
            return (bool)field.GetValue(seeker);
        }

        private static bool PrefabHomesOnJam(GameObject prefab)
        {
            if (PrefabCache.TryGetValue(prefab, out bool cached)) return cached;
            bool hom = false;
            try
            {
                var seeker = prefab.GetComponentInChildren<MissileSeeker>(true);
                hom = seeker != null && SeekerHomesOnJam(seeker);
            }
            catch { hom = false; }
            if (PrefabCache.Count > 256) PrefabCache.Clear();
            PrefabCache[prefab] = hom;
            return hom;
        }

        /// <summary>May this AI pilot's pod be fired at this target?</summary>
        private static bool Allow(Aircraft pilot, Unit target)
        {
            if (target == null || !HomesOnJam(target)) return true;
            float now = Time.time;
            if (!Decisions.TryGetValue(pilot, out var d) || d.Target != target || now >= d.Until)
            {
                float chance = WrongChance(pilot);
                bool wrong = UnityEngine.Random.value < chance;
                d = new Decision { Target = target, Until = now + Hold, JamAnyway = wrong };
                if (Decisions.Count > 128) Api.Prune(Decisions);
                Decisions[pilot] = d;
                string name = pilot.definition != null ? pilot.definition.unitName : pilot.name;
                string tname = target.definition != null && !string.IsNullOrEmpty(target.definition.unitName) ? target.definition.unitName : target.name;
                if (wrong)
                    Plugin.Log.LogInfo($"{name}: jamming {tname} despite its home-on-jam seeker (skill {Api.Skill(pilot):0.00}, {chance:P0} chance of this mistake).");
                else
                    Plugin.Log.LogInfo($"{name}: not jamming {tname}: it homes on jamming (skill {Api.Skill(pilot):0.00}, mistake chance {chance:P0}).");
            }
            return d.JamAnyway;
        }

        private static bool FirePrefix(JammingPod __instance, Unit owner, Unit target)
        {
            try
            {
                if (!Settings.Enabled.Value || !Settings.HomeOnJamAwareness.Value) return true;
                var pilot = owner as Aircraft;
                if (pilot == null || !Api.IsAi(pilot)) return true;
                return Allow(pilot, target);
            }
            catch
            {
                return true;
            }
        }
    }
}
