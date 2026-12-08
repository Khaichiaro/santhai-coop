using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Who planted each crop, and each player's farming skill: a crop grows at its planter's speed (the game's
    /// "farm day discount" skill shortens growing and fruiting), the same on every screen.
    /// - The planter is remembered by the crop's key (host keeps the list with the world: crop-owners.txt, and sends it
    ///   to friends with the world's object list).
    /// - Every player tells the others their farming skill (with their house state, see <see cref="HouseLevels"/>).
    /// - While a crop grows on any machine, the game reads "the player's" skill: for that moment it is the planter's.
    /// - Which machine grows it (the others show what it sends): the planter's, when the planter is in that map;
    ///   otherwise whoever runs the map.
    /// </summary>
    internal static class CropOwners
    {
        private static readonly Dictionary<string, ulong> _owners = new Dictionary<string, ulong>();
        private static readonly Dictionary<ulong, float> _skill = new Dictionary<ulong, float>();
        private static readonly List<(ulong id, float at)> _here = new List<(ulong, float)>();

        private static CoopSession S => CoopSession.Instance;
        internal static ulong Me => S != null ? S.Me.m_SteamID : 0;

        internal static float LocalSkill
        {
            get
            {
                var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                return p != null && p.Inventory != null && p.Inventory.SkilledValue != null ? p.Inventory.SkilledValue.SkilledFarmDayDiscount : 0f;
            }
        }

        internal static void SetSkill(ulong id, float v) => _skill[id] = v;

        /// <summary>The planter's skill, or null when we don't know it (then the game uses whoever plays here).</summary>
        internal static float? SkillOf(ulong id)
        {
            if (id == 0) return null;
            if (id == Me) return LocalSkill;
            return _skill.TryGetValue(id, out var v) ? v : (float?)null;
        }

        internal static ulong OwnerOf(string key) => key != null && _owners.TryGetValue(key, out var o) ? o : 0;

        internal static void Set(string key, ulong owner)
        {
            if (string.IsNullOrEmpty(key) || owner == 0) return;
            if (_owners.TryGetValue(key, out var was) && was == owner) return;
            _owners[key] = owner;
            _dirty = true;
        }

        internal static void Remove(string key)
        {
            if (key != null && _owners.Remove(key)) _dirty = true;
        }

        /// <summary>The machine that grows this crop: its planter if in this map, else the map's runner (or us, alone).</summary>
        internal static bool GrowsHere(string key, bool mapIsOurs)
        {
            ulong owner = OwnerOf(key);
            if (owner == 0 || S == null || !CoopFlow.InSharedWorld) return mapIsOurs;
            if (owner == Me) return true;
            return OwnerInMap(owner) ? false : mapIsOurs;
        }

        /// <summary>The machine that grows this crop is <paramref name="who"/>.</summary>
        internal static bool GrownBy(string key, ulong who)
        {
            ulong owner = OwnerOf(key);
            if (owner != 0 && (owner == Me || OwnerInMap(owner))) return who == owner;
            return who != 0 && who == MonsterSync.MapController;
        }

        private static float _hereAt = -1f;
        private static bool OwnerInMap(ulong id)
        {
            if (Time.unscaledTime - _hereAt > 0.5f)
            {
                _hereAt = Time.unscaledTime;
                _here.Clear();
                PlayerSync.Instance?.OthersInScene(HomeMaps.Current, _here);
            }
            foreach (var h in _here) if (h.id == id) return true;
            return false;
        }

        // ------------------------------------------------------------------ list: host keeps it, friends get it

        internal static void Write(BinaryWriter w)
        {
            w.Write(_owners.Count);
            foreach (var kv in _owners) { w.Write(kv.Key); w.Write(kv.Value); }
        }

        internal static void Read(BinaryReader r)
        {
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { string k = r.ReadString(); ulong o = r.ReadUInt64(); _owners[k] = o; }
        }

        private static string _world = "";
        private static bool _dirty;
        private static float _nextSave;

        private static string FileOf(string world) => Path.Combine(MpWorlds.WorldDir(world), "crop-owners.txt");

        internal static void Tick()
        {
            var s = S;
            string world = s != null && s.InLobby && !s.IsHost ? MpWorlds.LobbyWorldUid : MpWorlds.CurrentWorldUid;
            if (world != _world)
            {
                Save();
                // "" -> a world: keep what the host already sent us; another world starts clean
                if (!string.IsNullOrEmpty(_world) || IsHostWorld(world)) _owners.Clear();
                _dirty = false;
                _world = world ?? "";
                if (IsHostWorld(_world)) Load();
            }
            if (s == null || !s.InLobby) _skill.Clear();
            if (_dirty && Time.unscaledTime >= _nextSave) { _nextSave = Time.unscaledTime + 20f; Save(); }
        }

        private static bool IsHostWorld(string uid) => !string.IsNullOrEmpty(uid) && MpWorlds.WorldOf(uid) != null;

        internal static void Save()
        {
            if (!_dirty || !IsHostWorld(_world)) return;
            try
            {
                Directory.CreateDirectory(MpWorlds.WorldDir(_world));
                var lines = new List<string> { "# crop key	planter steam id" };
                foreach (var kv in _owners) lines.Add(kv.Key + "\t" + kv.Value);
                string f = FileOf(_world);
                File.WriteAllLines(f + ".tmp", lines);
                if (File.Exists(f)) File.Delete(f);
                File.Move(f + ".tmp", f);
                _dirty = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save crop planters: {e.Message}"); }
        }

        private static void Load()
        {
            try
            {
                string f = FileOf(_world);
                if (!File.Exists(f)) return;
                foreach (var line in File.ReadAllLines(f))
                {
                    if (line.StartsWith("#")) continue;
                    var p = line.Split('\t');
                    if (p.Length >= 2 && ulong.TryParse(p[1], out var o)) _owners[p[0]] = o;
                }
                Plugin.Log.LogInfo($"Loaded the planters of {_owners.Count} crop(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load crop planters: {e.Message}"); }
        }

        // ------------------------------------------------------------------ grow at the planter's speed

        [HarmonyPatch]
        private static class Patches
        {
            private static SkilledValuesData LocalValues
            {
                get
                {
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    return p != null && p.Inventory != null ? p.Inventory.SkilledValue : null;
                }
            }

            /// <summary>For the time the crop updates, "the player's" farming skill is its planter's.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(Plant), nameof(Plant.Update))]
            private static void Before(Plant __instance, out float? __state)
            {
                __state = null;
                try
                {
                    if (!CoopFlow.InSharedWorld || __instance == null) return;
                    var op = __instance.GetComponentInParent<ObjectPlaced>();
                    var skill = SkillOf(op != null ? OwnerOf(op.Key) : 0);
                    var v = LocalValues;
                    if (skill == null || v == null) return;
                    __state = v.SkilledFarmDayDiscount;
                    v.SkilledFarmDayDiscount = skill.Value;
                }
                catch { __state = null; }
            }

            [HarmonyFinalizer, HarmonyPatch(typeof(Plant), nameof(Plant.Update))]
            private static void After(float? __state)
            {
                if (__state == null) return;
                var v = LocalValues;
                if (v != null) v.SkilledFarmDayDiscount = __state.Value;
            }
        }
    }
}
