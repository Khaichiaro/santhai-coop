using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Pets and followers a player left to stay in a map (the game's follower list with a map name instead of
    /// "Following") belong to that map from then on, for everyone:
    ///  - every player tells the others where theirs stay (kind, name, map, last spot);
    ///  - whoever runs a map keeps the other players' stayers there as real NPCs (its own game makes its own), so they
    ///    are there even when their owner is away; the villager sync shows them to everyone in the map, and anyone may
    ///    pet / talk to them like a villager;
    ///  - while they follow their owner they are only the owner's (shown live, nobody else can touch them).
    /// </summary>
    internal static class StaySync
    {
        private class Entry { public ulong Owner; public string Uid, Key, Name, Map; public Vector2 Pos; public bool Following => Map == "Following"; }

        private static readonly HashSet<string> Animals = new HashSet<string> { "COW", "CHICK", "KIDCHICK", "FPIG", "FPIGKID", "BUFFALO" };

        /// <summary>A person of the world (a villager one can get to follow, after quests): only one of them in the world.</summary>
        internal static bool IsUniqueVillager(NPCCharacter n)
        {
            if (n == null || n.IsPet || n.CanFarm || n.IsPlayer || string.IsNullOrEmpty(n.NPCKey) || Animals.Contains(n.NPCKey)) return false;
            if (n.Team == 4 || n.tag == "Enemy" || n.GetComponent<AIController>() == null) return false;
            return n.tag == "NPC" || n.tag == "Interactable";
        }

        /// <summary>Kinds that are people placed in the maps (not made by the follower system): one of each in the world.</summary>
        private static readonly HashSet<string> NativeKinds = new HashSet<string>();

        /// <summary>A copy of someone's follower of this kind may be talked to (quests with that person go on).</summary>
        internal static bool IsTalkKind(NPCCharacter n) => n != null && (NativeKinds.Contains(n.NPCKey) || IsUniqueVillager(n));

        private static bool IsNative(NPCCharacter n) => n != null && !n.name.Contains("(Clone)") && n.gameObject.scene.IsValid();

        /// <summary>Someone else has this person with them / staying somewhere (its owner), 0 if nobody.</summary>
        internal static ulong ClaimedBy(string key)
        {
            foreach (var e in _all.Values) if (e.Owner != Me && e.Key == key) return e.Owner;
            return 0;
        }

        private static readonly Dictionary<string, Entry> _all = new Dictionary<string, Entry>(); // uid -> entry
        private static readonly Dictionary<string, Vector2> _lastPos = new Dictionary<string, Vector2>();
        private static string _sentSig;
        private static float _nextSend, _nextScan;
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>A stayer here (ours by the game, or one we keep for another player): shared like a villager.</summary>
        internal static bool IsStay(NPCCharacter n)
        {
            if (n == null) return false;
            if (n.GetComponent<StayCopy>() != null) return true;
            if (string.IsNullOrEmpty(n.UID) || !CoopFlow.InSharedWorld) return false;
            var nm = Santhai.npcManger;
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && f.UID == n.UID) return f.SceneStay != "Following" && !string.IsNullOrEmpty(f.SceneStay);
            return false;
        }

        /// <summary>The map id a follower's scene name stands for (a house map: its owner's copy).</summary>
        private static string MapOf(string scene, ulong owner)
        {
            if (!HomeMaps.IsHouseScene(scene)) return scene;
            var s = S;
            return s == null || owner == s.HostId.m_SteamID ? scene : scene + "@" + owner;
        }

        // ------------------------------------------------------------------ ours

        private static void SendOurs()
        {
            var s = S;
            var nm = Santhai.npcManger;
            if (s == null || nm == null || nm.FollowerList == null || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            // where ours stand now (if we are in their map)
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                if (n != null && !string.IsNullOrEmpty(n.UID) && n.GetComponent<StayCopy>() == null) _lastPos[n.UID] = n.transform.position;
            var list = new List<Entry>();
            foreach (var f in nm.FollowerList)
            {
                if (f == null || string.IsNullOrEmpty(f.UID) || string.IsNullOrEmpty(f.SceneStay)) continue;
                _lastPos.TryGetValue(f.UID, out var pos);
                list.Add(new Entry { Owner = Me, Uid = f.UID, Key = f.NPCKey, Name = f.Name ?? "", Map = f.SceneStay == "Following" ? "Following" : MapOf(f.SceneStay, Me), Pos = pos });
            }
            var sig = new System.Text.StringBuilder();
            foreach (var e in list) sig.Append(e.Uid).Append(e.Map).Append(e.Following ? 0 : Mathf.RoundToInt(e.Pos.x)).Append(e.Following ? 0 : Mathf.RoundToInt(e.Pos.y)).Append(';');
            string sg = sig.ToString();
            if (sg == _sentSig && Time.unscaledTime < _nextSend) return;
            _sentSig = sg; _nextSend = Time.unscaledTime + 15f;
            Remember(Me, list);
            if (s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.StayList, s.Me.m_SteamID, out var ms);
            w.Write((ushort)list.Count);
            foreach (var e in list) { w.Write(e.Uid); w.Write(e.Key ?? ""); w.Write(e.Name); w.Write(e.Map); w.Write(e.Pos.x); w.Write(e.Pos.y); }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static void Remember(ulong owner, List<Entry> list)
        {
            var drop = new List<string>();
            foreach (var kv in _all) if (kv.Value.Owner == owner) drop.Add(kv.Key);
            foreach (var k in drop) _all.Remove(k);
            foreach (var e in list) _all[e.Uid] = e;
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                int n = r.ReadUInt16();
                var list = new List<Entry>();
                for (int i = 0; i < n; i++)
                    list.Add(new Entry { Owner = owner, Uid = r.ReadString(), Key = r.ReadString(), Name = r.ReadString(), Map = r.ReadString(), Pos = new Vector2(r.ReadSingle(), r.ReadSingle()) });
                Remember(owner, list);
                if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) HideTaken(); // at once: never two of one person
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Stayers: {e.Message}"); }
        }

        // ------------------------------------------------------------------ the map's runner keeps the others' stayers

        private static readonly Dictionary<string, NPCCharacter> _kept = new Dictionary<string, NPCCharacter>();
        private static int _keptScene = -1;

        private static void Keep()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _keptScene) { _keptScene = scene.handle; _kept.Clear(); }
            bool runner = MonsterSync.MapController != 0 && MonsterSync.MapController == Me && !MonsterSync.PuppetMode;
            string map = HomeMaps.Current;
            var want = new HashSet<string>();
            if (runner)
                foreach (var e in _all.Values)
                    if (e.Owner != Me && e.Map == map) want.Add(e.Uid);
            // gone (picked up again by their owner, someone else runs the map now)
            var drop = new List<string>();
            foreach (var kv in _kept) if (!want.Contains(kv.Key) || kv.Value == null) drop.Add(kv.Key);
            foreach (var k in drop) { if (_kept[k] != null) Object.Destroy(_kept[k].gameObject); _kept.Remove(k); }
            foreach (var uid in want)
            {
                if (_kept.ContainsKey(uid)) continue;
                var e = _all[uid];
                var prefab = Santhai.npcManger != null ? Santhai.npcManger.FindNPCObjectResourceByKey(e.Key) : null;
                if (prefab == null) continue;
                Vector3 at = e.Pos != Vector2.zero ? (Vector3)e.Pos : (Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.transform.position : Vector3.zero);
                var npc = Object.Instantiate(prefab, at, Quaternion.identity);
                npc.UID = e.Uid; npc.Name = e.Name; npc.SceneStay = SceneManager.GetActiveScene().name;
                npc.CanSaveData = false; // never into our own save
                var tag = npc.gameObject.AddComponent<StayCopy>();
                tag.Owner = e.Owner; tag.Uid = e.Uid;
                _kept[uid] = npc;
                Plugin.Log.LogInfo($"Keeping {S?.NameOf(new Steamworks.CSteamID(e.Owner))}'s {e.Key} '{e.Name}' in {map} (left here by them).");
            }
        }

        // ------------------------------------------------------------------ one of each person in the world

        private static readonly List<GameObject> _hiddenNatives = new List<GameObject>();
        private static int _hideScene = -1;

        /// <summary>Someone else has this person (following them / staying where they left them): ours of the map goes.</summary>
        private static void HideTaken()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _hideScene) { _hideScene = scene.handle; _hiddenNatives.Clear(); }
            // back what is free again
            for (int i = _hiddenNatives.Count - 1; i >= 0; i--)
            {
                var go = _hiddenNatives[i];
                if (go == null) { _hiddenNatives.RemoveAt(i); continue; }
                var n = go.GetComponent<NPCCharacter>();
                if (n == null || ClaimedBy(n.NPCKey) == 0) { go.SetActive(true); _hiddenNatives.RemoveAt(i); }
            }
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.gameObject.scene != scene || string.IsNullOrEmpty(n.NPCKey) || n.tag == "Enemy" || n.Team == 4) continue;
                // a person placed in this map (the map's own one), not one made by the follower system (farm animals...)
                if (!IsNative(n)) continue;
                NativeKinds.Add(n.NPCKey);
                if (n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null || n.GetComponent<MonsterPuppet>() != null || n.transform.root.name.StartsWith("SanthaiCoop")) continue;
                if (IsMineFollower(n)) continue;
                ulong by = ClaimedBy(n.NPCKey);
                if (by == 0) continue;
                n.gameObject.SetActive(false);
                _hiddenNatives.Add(n.gameObject);
                Plugin.Log.LogInfo($"'{n.NPCKey}' is with {S?.NameOf(new Steamworks.CSteamID(by))}: ours of this map hidden (one of each in the world).");
            }
        }

        private static bool IsMineFollower(NPCCharacter n)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null || string.IsNullOrEmpty(n.UID)) return false;
            foreach (var f in nm.FollowerList) if (f != null && f.UID == n.UID) return true;
            return false;
        }

        /// <summary>We called someone who was with another player (both of us got that far in their quests): ours now.</summary>
        internal static void TakeOver(string key)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.NpcTake, s.Me.m_SteamID, out var ms);
            w.Write(key);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"'{key}' comes with us now (taken over from {S.NameOf(new Steamworks.CSteamID(ClaimedBy(key)))}).");
        }

        internal static void ReceiveTake(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string key = r.ReadString();
                var nm = Santhai.npcManger;
                if (nm == null || nm.FollowerList == null) return;
                string uid = null;
                foreach (var f in nm.FollowerList) if (f != null && f.NPCKey == key) { uid = f.UID; break; }
                if (uid == null) return;
                nm.RemoveFollowing(key); // the game's own: out of our list, back to their own life
                foreach (var n in Object.FindObjectsOfType<NPCCharacter>()) if (n != null && n.UID == uid) Object.Destroy(n.gameObject);
                _sentSig = null; // tell everyone right away
                Plugin.Log.LogInfo($"'{key}' went with {S?.NameOf(new Steamworks.CSteamID(from))} (they called them).");
                Santhai.AddActionText($"{key} ไปกับ {S?.NameOf(new Steamworks.CSteamID(from))} แล้ว", Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "npctake", 5f, permanence: false);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"NPC take: {e.Message}"); }
        }

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _all.Clear(); _kept.Clear(); _sentSig = null; return; }
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 2f;
            SendOurs();
            if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) { Keep(); HideTaken(); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>
            /// Calling a person who is with another player (their copy here, talked to like them): we get our own one
            /// of them, and they leave the other player. Both must have got that far in their quests (the game only
            /// offers the call then).
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.AddNPC))]
            private static bool BeforeAdd(NPCCharacter newNpc, string sceneStay)
            {
                try
                {
                    if (newNpc == null || newNpc.GetComponent<LiveTarget>() == null) return true;
                    var prefab = Santhai.npcManger.FindNPCObjectResourceByKey(newNpc.NPCKey);
                    if (prefab == null) return false;
                    TakeOver(newNpc.NPCKey);
                    var mine = Object.Instantiate(prefab, newNpc.transform.position, Quaternion.identity);
                    mine.UID = Santhai.GetUniqueID();
                    mine.Name = newNpc.Name;
                    mine.SceneStay = sceneStay;
                    var ai = mine.GetComponent<AIController>();
                    if (ai != null && sceneStay == "Following" && Santhai.playerManager != null) ai.SetLeader(Santhai.playerManager.Player.gameObject);
                    Santhai.npcManger.AddNPC(mine, sceneStay, sceneStay == "Following" ? "Following" : Santhai.sceneLoader.SceneKey);
                    newNpc.gameObject.SetActive(false); // their copy goes when they let go of it
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"NPC call: {e.Message}"); }
                return false;
            }
        }
    }

    /// <summary>Another player's pet / follower that stays in this map, kept here by the map's runner.</summary>
    internal class StayCopy : MonoBehaviour
    {
        public ulong Owner;
        public string Uid;
    }
}
