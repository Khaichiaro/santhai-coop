using System.Collections.Generic;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Every monster / villager / traveller prefab the game ships (Resources "Creatures/" and "NPCS/", the same lists
    /// the game itself loads), by NPCKey. Used when the map controller has something our copy of the map never
    /// spawned (another spawner type, a random visitor, a night monster...), so we can still show it.
    /// </summary>
    internal static class GameTemplates
    {
        private static Dictionary<string, GameObject> _byKey;

        internal static GameObject Find(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (_byKey == null) Load();
            return _byKey.TryGetValue(key, out var go) ? go : null;
        }

        /// <summary>
        /// The map's spawner for this kind tells each new spawn to start ("StartMethod"): a copy we make must get the
        /// same call, or it can stay in its not-yet-spawned state (invisible).
        /// </summary>
        internal static void ReplaySpawnStart(GameObject go, string key)
        {
            if (go == null || string.IsNullOrEmpty(key)) return;
            foreach (var sp in Resources.FindObjectsOfTypeAll<Spawner>())
            {
                if (sp == null || sp.Spawn == null || !sp.gameObject.scene.IsValid() || string.IsNullOrEmpty(sp.StartMethod)) continue;
                foreach (var prefab in sp.Spawn)
                {
                    var n = prefab != null ? prefab.GetComponent<NPCCharacter>() : null;
                    if (n == null || n.NPCKey != key) continue;
                    try { go.SendMessageUpwards(sp.StartMethod, sp.StartParameter, SendMessageOptions.DontRequireReceiver); }
                    catch (System.Exception e) { Plugin.Log.LogWarning($"Spawn start '{sp.StartMethod}' on {key}: {e.Message}"); }
                    if (_replayLogged.Add(key)) Plugin.Log.LogInfo($"Copies of '{key}' get the map spawner's start call '{sp.StartMethod}({sp.StartParameter})'.");
                    return;
                }
            }
        }

        private static readonly HashSet<string> _replayLogged = new HashSet<string>();

        /// <summary>
        /// Things the game spawns grow in from size 0 (a script that doesn't run on our copies). A copy made from one
        /// caught mid-grow stays size 0 = invisible: give it the kind's normal size (facing kept).
        /// </summary>
        internal static void FixSize(GameObject go, string key)
        {
            if (go == null) return;
            var s = go.transform.localScale;
            var cs = go.GetComponent<CharacterSystem>();
            if (cs != null) NpcPose.EnsureBaseSize(cs); // the size the game rebuilds it from when it turns
            s = go.transform.localScale;
            if (Mathf.Abs(s.x) > 0.05f && Mathf.Abs(s.y) > 0.05f) return;
            var prefab = Find(key);
            var n = prefab != null ? prefab.transform.localScale : Vector3.one;
            float nx = Mathf.Abs(n.x) > 0.05f ? Mathf.Abs(n.x) : 1f, ny = Mathf.Abs(n.y) > 0.05f ? Mathf.Abs(n.y) : 1f;
            go.transform.localScale = new Vector3(s.x < 0 ? -nx : nx, ny, s.z == 0 ? 1f : s.z);
            if (_sizeLogged.Add(key)) Plugin.Log.LogInfo($"Copy of '{key}' was size 0 (caught growing in): set to its normal size.");
        }

        private static readonly HashSet<string> _sizeLogged = new HashSet<string>();

        private static void Load()
        {
            _byKey = new Dictionary<string, GameObject>();
            foreach (var folder in new[] { "Creatures", "NPCS" })
            {
                try
                {
                    foreach (var n in Resources.LoadAll<NPCCharacter>(folder))
                        if (n != null && !string.IsNullOrEmpty(n.NPCKey) && !BoxingRings.IsCalmForm(n) && !_byKey.ContainsKey(n.NPCKey)) _byKey[n.NPCKey] = n.gameObject;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Could not read game prefabs in '{folder}': {e.Message}"); }
            }
            Plugin.Log.LogInfo($"Game prefabs for showing other players' monsters/NPCs: {_byKey.Count} kinds.");
        }
    }
}
