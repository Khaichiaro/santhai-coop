using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Pets and followers (the game's follower list) in a shared world. Everyone has their own: a person one can get
    /// to follow after quests (Chef J...) can be with several players at once; whoever hasn't got them yet still meets
    /// them in the village as usual. Story people and the rest of the map are shared as always.
    ///  - Following their owner: shown live to the others (see LiveSync), with the owner's name above and their hair
    ///    in the owner's colour, so two of the same person are told apart. Nobody else can touch them.
    ///  - Left to stay in a map: they stay there for everyone (whoever runs the map keeps the others' ones as real
    ///    NPCs), anyone may pet / talk to / feed them, but only their owner can call them.
    /// </summary>
    internal static class StaySync
    {
        private class Entry { public ulong Owner; public string Uid, Key, Name, Map; public Vector2 Pos; public bool Following => Map == "Following"; }

        /// <summary>Another player has one of this kind with them or staying somewhere (our own one of the map stays).</summary>
        internal static bool OtherHasKind(string key)
        {
            foreach (var e in _all.Values) if (e.Owner != Me && e.Key == key) return true;
            return false;
        }

        /// <summary>Whose stayer this is (0 = not a stayer).</summary>
        internal static ulong StayOwner(NPCCharacter n)
        {
            if (n == null) return 0;
            var c = n.GetComponent<StayCopy>();
            if (c != null) return c.Owner;
            var tag = n.GetComponent<OwnerTag>();
            if (tag != null) return tag.Owner;
            return IsOwnStay(n) ? Me : 0;
        }

        private static bool IsOwnStay(NPCCharacter n)
        {
            if (n == null || !CoopFlow.InSharedWorld) return false;
            var nm = Santhai.npcManger;
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && (string.IsNullOrEmpty(n.UID) ? string.IsNullOrEmpty(f.UID) && f.NPCKey == n.NPCKey : f.UID == n.UID))
                        return f.SceneStay != "Following" && !string.IsNullOrEmpty(f.SceneStay);
            return false;
        }

        private static readonly Dictionary<string, Entry> _all = new Dictionary<string, Entry>(); // uid -> entry
        private static readonly Dictionary<string, Vector2> _lastPos = new Dictionary<string, Vector2>();
        private static string _sentSig;
        private static float _nextSend, _nextScan;
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>A stayer here (ours by the game, or one we keep for another player): shared like a villager.</summary>
        internal static bool IsStay(NPCCharacter n) => n != null && (n.GetComponent<StayCopy>() != null || IsOwnStay(n));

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
                if (n != null && n.GetComponent<StayCopy>() == null && n.GetComponent<LiveTarget>() == null && !string.IsNullOrEmpty(n.NPCKey))
                    _lastPos[string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID] = n.transform.position;
            var list = new List<Entry>();
            foreach (var f in nm.FollowerList)
            {
                if (f == null || string.IsNullOrEmpty(f.SceneStay)) continue;
                string uid = string.IsNullOrEmpty(f.UID) ? "KEY:" + f.NPCKey : f.UID; // (a person placed in a map may have none)
                _lastPos.TryGetValue(uid, out var pos);
                list.Add(new Entry { Owner = Me, Uid = uid, Key = f.NPCKey, Name = f.Name ?? "", Map = f.SceneStay == "Following" ? "Following" : MapOf(f.SceneStay, Me), Pos = pos });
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
                var sig = new System.Text.StringBuilder();
                foreach (var e in list) if (!e.Following) sig.Append(e.Key).Append('@').Append(e.Map).Append(' ');
                string sg = sig.ToString();
                if (!_heardSig.TryGetValue(owner, out var was) || was != sg)
                {
                    _heardSig[owner] = sg;
                    Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))}'s pets / followers left in maps: {(sg.Length > 0 ? sg : "(none)")}");
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Stayers: {e.Message}"); }
        }

        // ------------------------------------------------------------------ the map's runner keeps the others' stayers

        private static readonly Dictionary<string, NPCCharacter> _kept = new Dictionary<string, NPCCharacter>();
        private static readonly Dictionary<ulong, string> _heardSig = new Dictionary<ulong, string>();
        private static readonly HashSet<string> _noPrefabLogged = new HashSet<string>();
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
                if (prefab == null) { var t = GameTemplates.Find(e.Key); if (t != null) prefab = t.GetComponent<NPCCharacter>(); }
                if (prefab == null) { if (_noPrefabLogged.Add(e.Key)) Plugin.Log.LogInfo($"Can't keep {e.Key} here: no prefab of it on this machine."); continue; }
                Vector3 at = e.Pos != Vector2.zero ? (Vector3)e.Pos : (Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.transform.position : Vector3.zero);
                var npc = Object.Instantiate(prefab, at, Quaternion.identity);
                npc.UID = e.Uid; npc.Name = e.Name; npc.SceneStay = SceneManager.GetActiveScene().name;
                npc.CanSaveData = false; // never into our own save
                var tag = npc.gameObject.AddComponent<StayCopy>();
                tag.Owner = e.Owner; tag.Uid = e.Uid;
                OwnerTag.Put(npc.gameObject, e.Owner);
                _kept[uid] = npc;
                Plugin.Log.LogInfo($"Keeping {S?.NameOf(new Steamworks.CSteamID(e.Owner))}'s {e.Key} '{e.Name}' in {map} (left here by them).");
            }
        }

        /// <summary>Our own stayers here get our name and colour too (everyone sees the same).</summary>
        private static void TagOwn()
        {
            var scene = SceneManager.GetActiveScene();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                if (n != null && n.gameObject.scene == scene && n.GetComponent<OwnerTag>() == null && IsOwnStay(n)) OwnerTag.Put(n.gameObject, Me);
        }

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _all.Clear(); _kept.Clear(); _sentSig = null; return; }
            if (CoopFlow.InSharedWorld) NativeWatch.Tick();
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 2f;
            SendOurs();
            if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) { Keep(); TagOwn(); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Only its owner can call a pet / follower: someone else's (staying here, or following them) can't be.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.AddNPC))]
            private static bool BeforeAdd(NPCCharacter newNpc)
            {
                try
                {
                    if (newNpc == null || !CoopFlow.InSharedWorld) return true;
                    ulong owner = 0;
                    var tag = newNpc.GetComponent<OwnerTag>();
                    if (tag != null) owner = tag.Owner;
                    var lt = newNpc.GetComponent<LiveTarget>();
                    if (lt != null) owner = lt.Owner;
                    if (owner == 0 || owner == Me) return true;
                    string who = S != null ? S.NameOf(new Steamworks.CSteamID(owner)) : "?";
                    Santhai.AddActionText($"{newNpc.Name} เป็นของ {who} - เรียกได้แค่เจ้าของ", Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                    Plugin.Log.LogInfo($"Calling {newNpc.NPCKey}: it is {who}'s, not ours.");
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"NPC call: {e.Message}"); return true; }
            }
        }
    }

    /// <summary>
    /// Whose pet / follower this is, shown above its head; a person (with hair) gets their hair in the owner's colour.
    /// </summary>
    internal class OwnerTag : MonoBehaviour
    {
        public ulong Owner;
        public string Label;
        public Color Tint;
        internal static readonly List<OwnerTag> All = new List<OwnerTag>();

        private static readonly Color[] Palette =
        {
            new Color(0.40f, 0.62f, 1f), new Color(1f, 0.45f, 0.45f), new Color(0.45f, 0.95f, 0.50f),
            new Color(0.78f, 0.52f, 1f), new Color(1f, 0.75f, 0.30f),
        };

        internal static OwnerTag Put(GameObject go, ulong owner)
        {
            if (go == null || owner == 0) return null;
            var t = go.GetComponent<OwnerTag>() ?? go.AddComponent<OwnerTag>();
            if (t.Owner == owner) return t;
            t.Owner = owner;
            var s = CoopSession.Instance;
            t.Label = s != null ? s.NameOf(new Steamworks.CSteamID(owner)) : owner.ToString();
            t.Tint = Palette[(int)(owner % (ulong)Palette.Length)]; // the name's colour (the look itself stays as it is)
            return t;
        }

        private void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        private void OnDisable() => All.Remove(this);
    }

    /// <summary>
    /// The people a player can win over with quests (Chef J, Chin, Grean, the white bear): each player's own. When the
    /// map's own one goes away on this machine, the log says when and why (the game took them away because they are in
    /// our followers list, the game's hours, something switched them off...).
    /// </summary>
    internal static class NativeWatch
    {
        internal static readonly string[] Keys = { "JAY", "CHIN", "GREAN", "BEAR" };
        private static int _scene = -1;

        internal static void Tick()
        {
            var sc = SceneManager.GetActiveScene();
            if (sc.handle == _scene || Santhai.IsLoadingScene || Time.timeSinceLevelLoad < 0.3f) return;
            _scene = sc.handle;
            var nm = Santhai.npcManger;
            var sb = new System.Text.StringBuilder();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || System.Array.IndexOf(Keys, n.NPCKey) < 0) continue;
                if (n.GetComponent<LiveTarget>() != null || n.GetComponent<StayCopy>() != null || n.transform.root.name.StartsWith("SanthaiCoop")) continue;
                if (n.GetComponent<Watcher>() == null) n.gameObject.AddComponent<Watcher>().Key = n.NPCKey;
                sb.Append(n.NPCKey).Append('(').Append(n.name).Append(") ");
            }
            var list = new System.Text.StringBuilder();
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && System.Array.IndexOf(Keys, f.NPCKey) >= 0) list.Append(f.NPCKey).Append('=').Append(string.IsNullOrEmpty(f.SceneStay) ? "''" : f.SceneStay).Append(' ');
            var hours = new System.Text.StringBuilder();
            if (nm != null) foreach (var k in Keys) { try { if (!nm.IsNPCInTime(k, sc.name)) hours.Append(k).Append(' '); } catch { } }
            Plugin.Log.LogInfo($"Quest people in {sc.name}: here {(sb.Length > 0 ? sb.ToString() : "(none)")}| in our followers list: {(list.Length > 0 ? list.ToString() : "(none)")}| off-hours now: {(hours.Length > 0 ? hours.ToString() : "(none)")}");
        }

        private class Watcher : MonoBehaviour
        {
            public string Key;
            private void OnDisable()
            {
                if (Santhai.IsLoadingScene || !gameObject.scene.isLoaded) return;
                var st = System.Environment.StackTrace.Split('\n');
                var why = new System.Text.StringBuilder();
                for (int i = 2; i < st.Length && i < 9; i++) why.Append(st[i].Trim()).Append(" / ");
                Plugin.Log.LogWarning($"Quest person {Key} ({name}) switched off here after {Time.timeSinceLevelLoad:0.0}s: {why}");
            }
            private void OnDestroy()
            {
                if (Santhai.IsLoadingScene || !gameObject.scene.isLoaded) return;
                bool inList = false;
                var nm = Santhai.npcManger;
                if (nm != null && nm.FollowerList != null) foreach (var f in nm.FollowerList) if (f != null && f.NPCKey == Key) inList = true;
                Plugin.Log.LogWarning($"Quest person {Key} ({name}) taken away here after {Time.timeSinceLevelLoad:0.0}s" + (inList ? " (the game does that when they are in our followers list)" : ""));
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
