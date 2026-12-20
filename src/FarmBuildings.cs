using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Buildings you go into (animal pens) in a shared world.
    /// - The game keeps a pen's upgrade in the save of whoever upgraded it ("FARM_&lt;their character&gt;_UPGRADED_&lt;building key&gt;"),
    ///   so nobody else saw it. Here a pen's upgrade is one for everyone: whoever upgrades (or finds it in their own save)
    ///   tells the host, the host keeps the list with the world (and in its own save) and sends it to everyone,
    ///   and every screen shows those pens upgraded (inside: the bigger pen with its tank and room; outside: its look).
    /// - Everyone tells the others which pen they are in (pens of the same kind are one scene, told apart by the building).
    /// - A building can't be taken down while animals are left in it or another player is inside.
    /// </summary>
    internal static class FarmBuildings
    {
        private const string Mark = "_UPGRADED_";

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        private static readonly HashSet<string> _upgraded = new HashSet<string>();   // pens upgraded (building keys)
        private static readonly HashSet<string> _told = new HashSet<string>();       // told the host already (guest)
        private static readonly Dictionary<ConstructionUpgraded, string> _looks = new Dictionary<ConstructionUpgraded, string>();
        private static readonly Dictionary<ulong, string> _penOf = new Dictionary<ulong, string>();
        private static string _world = "", _sentPen;
        private static float _nextLook, _nextBroadcast, _nextPenSend;
        private static bool _dirty;
        private static int _describedScene = -1;

        internal static void Tick()
        {
            var s = S;
            TrackWorld();
            if (s == null || !s.InLobby) { _upgraded.Clear(); _told.Clear(); _looks.Clear(); _penOf.Clear(); _sentPen = null; return; }
            if (!CoopFlow.InSharedWorld || Time.unscaledTime < _nextLook) return;
            _nextLook = Time.unscaledTime + 0.5f;
            if (_penOf.Count > 0) foreach (var id in _penOf.Keys.ToList()) if (!s.Peers.ContainsKey(id)) _penOf.Remove(id);
            SendPen();
            if (!Santhai.IsLoadingScene) ShowUpgrades();
            if (s.IsHost) Broadcast(false);
        }

        // ------------------------------------------------------------------ upgrades

        /// <summary>"FARM_&lt;character&gt;_UPGRADED_&lt;building key&gt;" -> the building key.</summary>
        private static string PenKeyOf(string saveKey)
        {
            if (string.IsNullOrEmpty(saveKey)) return null;
            int at = saveKey.IndexOf(Mark);
            if (at < 0) return null;
            string key = saveKey.Substring(at + Mark.Length);
            return key.Length > 0 ? key : null;
        }

        /// <summary>A pen we see upgraded (we just did it, or our own save has it): one for everyone.</summary>
        private static void Tell(string key, string why)
        {
            var s = S;
            if (string.IsNullOrEmpty(key) || s == null || !s.InLobby || !CoopFlow.InSharedWorld) return;
            if (s.IsHost) { Keep(key, why); return; }
            _upgraded.Add(key);
            if (!_told.Add(key)) return;
            Plugin.Log.LogInfo($"Pen {key} is upgraded ({why}): telling the host, so it is upgraded for everyone.");
            using var w = Protocol.BeginOwned(MsgType.FarmUpgrades, s.Me.m_SteamID, out var ms);
            w.Write(1); w.Write(key);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>Host: a pen upgraded for good (with the world, and in our save so the game itself has it too).</summary>
        private static void Keep(string key, string why)
        {
            if (!_upgraded.Add(key)) return;
            _dirty = true; _nextBroadcast = 0f;
            var pm = Santhai.playerManager;
            if (pm != null && pm.Player != null)
            {
                string saveKey = "FARM_" + pm.Player.UID + Mark + key;
                if (!Santhai.KeySaveNumber.Contains(saveKey)) Santhai.KeySaveNumber.Add(saveKey); // (written at the next save)
            }
            Plugin.Log.LogInfo($"Pen {key} is upgraded ({why}): upgraded for everyone.");
        }

        private static void Broadcast(bool force)
        {
            var s = S;
            if (s == null || !s.IsHost || s.Peers.Count == 0 || _upgraded.Count == 0) return;
            if (!force && Time.unscaledTime < _nextBroadcast) return;
            _nextBroadcast = Time.unscaledTime + 15f;
            using var w = Protocol.BeginOwned(MsgType.FarmUpgrades, s.Me.m_SteamID, out var ms);
            w.Write(_upgraded.Count);
            foreach (var k in _upgraded) w.Write(k);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                var s = S;
                if (s == null || !s.InLobby) return;
                using var r = Protocol.OpenPayload(data);
                int n = r.ReadInt32();
                var keys = new List<string>();
                for (int i = 0; i < n; i++) keys.Add(r.ReadString());
                if (s.IsHost)
                {
                    if (owner == Me) return;
                    foreach (var k in keys) Keep(k, $"{s.NameOf(new CSteamID(owner))} upgraded it / has it in their save");
                }
                else if (owner == s.HostId.m_SteamID)
                {
                    int before = _upgraded.Count;
                    foreach (var k in keys) _upgraded.Add(k); // (an upgrade is never taken back)
                    if (_upgraded.Count != before) Plugin.Log.LogInfo($"Upgraded pens in this world: {_upgraded.Count}.");
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pen upgrades: {e.Message}"); }
        }

        /// <summary>Pens here (inside one, and the buildings in this map) look the way the world's list says.</summary>
        private static void ShowUpgrades()
        {
            var fu = Object.FindObjectOfType<FarmUpgrader>();
            if (fu != null && fu.Upgraded != null)
            {
                string key = PenKeyOf(fu.Suffix); // (set once the game has checked its own save)
                if (key != null)
                {
                    if (fu.Upgraded.activeSelf) { if (!_upgraded.Contains(key)) Tell(key, "found upgraded here"); }
                    else if (_upgraded.Contains(key))
                    {
                        fu.BuildingUpgraded();
                        Plugin.Log.LogInfo($"Pen {key}: upgraded in this world, shown upgraded here too.");
                    }
                    if (fu.Upgraded.activeSelf) Describe(fu, key);
                }
            }
            if (_looks.Count == 0) return;
            List<ConstructionUpgraded> gone = null;
            foreach (var kv in _looks)
            {
                if (kv.Key == null) { (gone ??= new List<ConstructionUpgraded>()).Add(kv.Key); continue; }
                var up = kv.Key.Upgraded;
                if (up != null && !up.activeSelf && _upgraded.Contains(kv.Value)) up.SetActive(true);
            }
            if (gone != null) foreach (var g in gone) _looks.Remove(g);
        }

        /// <summary>Once per visit: what the upgraded pen is made of and the room it gives (to check it against the game).</summary>
        private static void Describe(FarmUpgrader fu, string key)
        {
            var sc = SceneManager.GetActiveScene();
            if (sc.handle == _describedScene) return;
            _describedScene = sc.handle;
            try
            {
                var kinds = new SortedSet<string>();
                foreach (var c in fu.Upgraded.GetComponentsInChildren<Component>(true))
                    if (c != null && !(c is Transform) && !(c is SpriteRenderer)) kinds.Add(c.GetType().Name);
                var rooms = fu.Upgraded.GetComponentsInChildren<LevelConfig>(true).Select(c => c.MinionDropLimited.ToString());
                var cfg = Santhai.SceneConfig;
                Plugin.Log.LogInfo($"Pen {key} (upgraded): room {(cfg != null ? cfg.MinionDropLimited.ToString() : "?")}" +
                                   $" (level settings in the upgrade: {string.Join(",", rooms)}); parts: {string.Join(" ", kinds.Take(40))}");
            }
            catch (System.Exception e) { Plugin.Log.LogInfo($"Pen {key}: couldn't describe it ({e.Message})."); }
        }

        // ------------------------------------------------------------------ host: kept with the world

        private static string StoreFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "pen_upgrades.txt");

        private static void TrackWorld()
        {
            var s = S;
            string world = s != null && s.InLobby && s.IsHost ? MpWorlds.CurrentWorldUid ?? "" : "";
            if (world == _world) { if (_dirty) Save(); return; }
            if (_dirty) Save();
            _world = world;
            if (string.IsNullOrEmpty(world)) return;
            _upgraded.Clear();
            string file = StoreFile(world);
            if (!File.Exists(file)) return;
            try
            {
                foreach (var line in File.ReadAllLines(file)) { string k = line.Trim(); if (k.Length > 0) _upgraded.Add(k); }
                Plugin.Log.LogInfo($"Loaded {_upgraded.Count} upgraded pen(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load pen upgrades: {e.Message}"); }
        }

        private static void Save()
        {
            _dirty = false;
            if (string.IsNullOrEmpty(_world) || MpWorlds.WorldOf(_world) == null) return;
            try
            {
                Directory.CreateDirectory(MpWorlds.WorldDir(_world));
                string file = StoreFile(_world);
                File.WriteAllLines(file + ".tmp", _upgraded);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save pen upgrades: {e.Message}"); }
        }

        // ------------------------------------------------------------------ who is in which pen

        private static string PenOf(string scene, string sceneKey) => StaySync.PenMap(scene, scene, sceneKey);

        private static void SendPen()
        {
            var s = S;
            string scene = SceneManager.GetActiveScene().name;
            string now = Santhai.IsLoadingScene || !StaySync.IsBuilt(scene) || Santhai.sceneLoader == null ? "" : PenOf(scene, Santhai.sceneLoader.SceneKey);
            if (now == _sentPen && Time.unscaledTime < _nextPenSend) return;
            _sentPen = now; _nextPenSend = Time.unscaledTime + 10f;
            if (s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.PenHere, s.Me.m_SteamID, out var ms);
            w.Write(now);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceivePen(ulong owner, byte[] data)
        {
            try
            {
                if (owner == Me) return;
                using var r = Protocol.OpenPayload(data);
                _penOf[owner] = r.ReadString();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pen here: {e.Message}"); }
        }

        /// <summary>The building key of the pen a player is in, when they are in one of <paramref name="mapId"/> (for warping to them).</summary>
        internal static string PenKeyOfPlayer(ulong owner, string mapId)
        {
            if (!_penOf.TryGetValue(owner, out var pen) || string.IsNullOrEmpty(pen)) return "";
            string scene = HomeMaps.SceneOf(mapId, out _);
            return pen.StartsWith(scene + "#") ? pen.Substring(scene.Length + 1) : "";
        }

        private static List<string> PeopleIn(string scene, string sceneKey)
        {
            var names = new List<string>();
            var s = S;
            if (s == null) return names;
            string pen = PenOf(scene, sceneKey);
            foreach (var kv in _penOf)
                if (kv.Key != Me && s.Peers.ContainsKey(kv.Key) && kv.Value == pen) names.Add(s.NameOf(new CSteamID(kv.Key)));
            return names;
        }

        private static void Refuse(string th, string en)
        {
            Santhai.PlayErrorSound();
            Santhai.ShowText(Santhai.Language == Santhai.GameLanguage.TH ? th : en);
        }

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>We upgraded a pen.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(GUIUpgrade), "Upgrading")]
            private static void AfterUpgrade(GUIUpgrade __instance)
            {
                try
                {
                    string k = __instance.KeyAfterUpdgraded;
                    if (CoopFlow.InSharedWorld && k != null && k.Contains("FARM")) Tell(PenKeyOf(k), "upgraded by us");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Pen upgrade: {e.Message}"); }
            }

            /// <summary>A pen building's look outside: by our own save in the game; upgraded for everyone if the world says so.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ConstructionUpgraded), nameof(ConstructionUpgraded.ApplyKey))]
            private static void AfterLook(ConstructionUpgraded __instance, string key)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || __instance == null || string.IsNullOrEmpty(key)) return;
                    _looks[__instance] = key;
                    var up = __instance.Upgraded;
                    if (up == null) return;
                    if (up.activeSelf) { if (!_upgraded.Contains(key)) Tell(key, "our save has it"); }
                    else if (_upgraded.Contains(key)) up.SetActive(true);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Pen look: {e.Message}"); }
            }

            /// <summary>Taking a building down: not while animals are left in it or someone else is inside.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ConstructionObject), nameof(ConstructionObject.RemoveThis))]
            private static bool BeforeRemove(ConstructionObject __instance)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || __instance == null) return true;
                    var door = __instance.GetComponentInChildren<TeleportOnPress>(true);
                    if (door == null || string.IsNullOrEmpty(door.EnterScene)) return true; // not one you go into
                    string scene = door.EnterScene;
                    string key = !string.IsNullOrEmpty(door.EnterSceneKey) ? door.EnterSceneKey : __instance.Key;
                    int n = StaySync.StayingIn(scene, key, out string one);
                    if (n > 0)
                    {
                        Plugin.Log.LogInfo($"Not taking down the building to {scene} ({key}): {n} animal(s) left in it ({one}...).");
                        Refuse($"ยังมีสัตว์อยู่ข้างใน {n} ตัว ย้ายออกก่อนถึงจะรื้อได้", $"{n} animal(s) still inside: move them out first");
                        return false;
                    }
                    var inside = PeopleIn(scene, key);
                    if (inside.Count > 0)
                    {
                        Plugin.Log.LogInfo($"Not taking down the building to {scene} ({key}): {string.Join(", ", inside)} inside.");
                        Refuse($"{string.Join(", ", inside)} อยู่ข้างใน รอให้ออกมาก่อนถึงจะรื้อได้", $"{string.Join(", ", inside)} is inside: wait until they come out");
                        return false;
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Taking down a building: {e.Message}"); }
                return true;
            }
        }
    }
}
