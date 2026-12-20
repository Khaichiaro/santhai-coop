using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The game's NPCManager.FindNPCObjectResourceByKey loads every resource in the game (Resources.LoadAll) on each
    /// call - for a villager kind that has no prefab it does that and finds nothing. The mod asks it for the villagers
    /// around every few seconds: a 0.4-0.8 s freeze each time in the village. The prefabs never change: looked up once.
    /// </summary>
    [HarmonyPatch]
    internal static class PrefabCache
    {
        private static Dictionary<string, NPCCharacter> _byKey;

        private static bool Ready()
        {
            if (_byKey != null) return true;
            var all = Resources.LoadAll<NPCCharacter>("");
            if (all == null || all.Length == 0) return false; // nothing loaded yet
            _byKey = new Dictionary<string, NPCCharacter>();
            foreach (var n in all)
                if (n != null && n.NPCKey != null && !_byKey.ContainsKey(n.NPCKey)) _byKey[n.NPCKey] = n; // (the game takes the first)
            Plugin.Log.LogInfo($"NPC prefabs: {_byKey.Count} kinds looked up once (the game loaded them all again on every lookup).");
            return true;
        }

        /// <summary>The game's character of that kind (its prefab), or null.</summary>
        internal static NPCCharacter Get(string key) => key != null && Ready() && _byKey.TryGetValue(key, out var p) ? p : null;

        [HarmonyPrefix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.FindNPCObjectResourceByKey))]
        private static bool Find(string npckey, ref NPCCharacter __result)
        {
            try
            {
                if (!Ready()) return true; // the game's own way
                __result = Get(npckey);
                return false;
            }
            catch { return true; }
        }
    }
}
