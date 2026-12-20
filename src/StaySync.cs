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
        private class Entry { public ulong Owner; public string Uid, Key, Name, Map; public Vector2 Pos; public byte Flags; public bool Following => Map == "Following"; }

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

        private static readonly Dictionary<string, Entry> _all = new Dictionary<string, Entry>(); // owner/uid -> entry
        private static string K(ulong owner, string uid) => owner + "/" + uid;
        private static readonly Dictionary<string, Vector2> _lastPos = new Dictionary<string, Vector2>();
        private static string _sentSig;
        private static float _nextSend, _nextScan;
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;
        private static ulong HostId => S != null ? S.HostId.m_SteamID : 0;

        /// <summary>Our follower list has this one (the real one is ours: no copy of it for anyone else).</summary>
        private static bool OwnHas(string uid)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null || string.IsNullOrEmpty(uid)) return false;
            foreach (var f in nm.FollowerList)
                if (f != null && (f.UID == uid || (string.IsNullOrEmpty(f.UID) && uid == "KEY:" + f.NPCKey))) return true;
            return false;
        }

        /// <summary>The name its owner gave it (their list), if heard.</summary>
        internal static string NameOf(ulong owner, string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            return _all.TryGetValue(K(owner, uid), out var e) && !string.IsNullOrEmpty(e.Name) ? e.Name : null;
        }

        /// <summary>Who has this one in their list now (0 = nobody we heard of), and whether it follows them.</summary>
        internal static ulong HolderOf(string uid, out bool following)
        {
            following = false;
            ulong who = 0;
            foreach (var e in _all.Values)
            {
                if (e.Uid != uid) continue;
                if (e.Following) { following = true; return e.Owner; }
                if (who == 0 || e.Owner == HostId) who = e.Owner;
            }
            return who;
        }

        /// <summary>How many pets / animals stay in this map (everyone's: the pen is one for all).</summary>
        internal static int StayingHere(string scene, string sceneKey)
        {
            var uids = new HashSet<string>();
            var nm = Santhai.npcManger;
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && f.SceneStay == scene && f.SceneKey == sceneKey) uids.Add(string.IsNullOrEmpty(f.UID) ? "KEY:" + f.NPCKey : f.UID);
            string map = HereMap;
            foreach (var e in _all.Values) if (e.Owner != Me && !e.Following && e.Map == map) uids.Add(e.Uid);
            return uids.Count;
        }

        /// <summary>Our list changed (a farm animal handed over): tell everyone now, not at the next look.</summary>
        internal static void SendNow() { _nextScan = 0f; _nextSend = 0f; _sentSig = null; }

        /// <summary>A copy we keep here becomes something else (ours now): let it go without removing it.</summary>
        internal static void Forget(string uid) { if (uid != null) _kept.Remove(uid); }

        /// <summary>
        /// A copy of someone else's pet / person: its id made different from ours (quest people like the white bear
        /// have one fixed id for every player, so the game and we would take their copy for our own one).
        /// Which one it stands for stays on its StayCopy / OwnerTag.
        /// </summary>
        internal static void MarkNotOurs(NPCCharacter n, ulong owner)
        {
            if (n == null || owner == 0 || owner == Me || string.IsNullOrEmpty(n.UID) || n.UID.Contains("@coop")) return;
            if (AnimalSync.IsShared(n)) return; // a farm animal is one animal whoever has it: same id everywhere
            n.UID = n.UID + "@coop" + owner;
        }

        private static readonly Dictionary<string, GameObject> _liveNow = new Dictionary<string, GameObject>();

        /// <summary>
        /// Someone's pet / person / animal shows up live (it follows them now): the one standing here for them goes at
        /// once - their list saying so comes up to 2 s later (others saw it twice meanwhile).
        /// </summary>
        internal static void NowFollowing(ulong owner, string kind, string uid, GameObject live)
        {
            if (string.IsNullOrEmpty(uid) || owner == 0 || owner == Me) return;
            bool shared = SharedKind(kind);
            _liveNow[shared ? uid : uid + "@" + owner] = live;
            foreach (var k in new List<string>(_kept.Keys))
            {
                var n = _kept[k];
                if (n == null) continue;
                var sc = n.GetComponent<StayCopy>();
                if (sc == null || sc.Uid != uid || (!shared && sc.Owner != owner)) continue;
                Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))}'s {n.NPCKey} follows them now: the one kept here goes at once.");
                Object.Destroy(n.gameObject);
                _kept.Remove(k); _keptSince.Remove(k);
            }
            // one left standing for it here that we don't keep (from a handover while someone else ran the map)
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true))
            {
                var sc = n != null ? n.GetComponent<StayCopy>() : null;
                if (sc == null || sc.Uid != uid || (!shared && sc.Owner != owner) || VillagerSync.IsCopy(n)) continue;
                Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))}'s {n.NPCKey} follows them now: the one left standing here goes at once.");
                VillagerSync.Instance?.Forget(n);
                Object.Destroy(n.gameObject);
            }
            if (VillagerSync.Instance != null) VillagerSync.Instance.DropStayer(owner, uid, shared);
            if (!shared || live == null) return;
            // a farm animal someone rides: our own one of it here hides meanwhile (it comes back where they left it)
            var scene = SceneManager.GetActiveScene();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.gameObject.scene != scene || n.GetComponent<LiveTarget>() != null || n.GetComponent<StayCopy>() != null || VillagerSync.IsCopy(n)) continue;
                if (AnimalSync.UidOf(n) != uid) continue;
                if (VillagerSync.Instance != null) VillagerSync.Instance.Forget(n);
                n.gameObject.SetActive(false);
                _hiddenForLive.Add(new HiddenLive { Npc = n, Live = live, Last = live.transform.position });
                Plugin.Log.LogInfo($"Our {n.NPCKey} is shown live by {S?.NameOf(new Steamworks.CSteamID(owner))} (riding it): ours hides meanwhile.");
            }
        }

        private class HiddenLive { public NPCCharacter Npc; public GameObject Live; public Vector3 Last; }
        private static readonly List<HiddenLive> _hiddenForLive = new List<HiddenLive>();

        /// <summary>Someone shows this one live now (following / ridden by them).</summary>
        internal static bool ShownLive(string uid, ulong owner)
        {
            if (string.IsNullOrEmpty(uid)) return false;
            return (_liveNow.TryGetValue(uid, out var a) && a != null) || (_liveNow.TryGetValue(uid + "@" + owner, out var b) && b != null);
        }

        private static void RestoreHidden()
        {
            for (int i = _hiddenForLive.Count - 1; i >= 0; i--)
            {
                var h = _hiddenForLive[i];
                if (h.Live != null) { h.Last = h.Live.transform.position; continue; }
                _hiddenForLive.RemoveAt(i);
                if (h.Npc == null) continue;
                h.Npc.transform.position = h.Last;
                h.Npc.gameObject.SetActive(true);
                Plugin.Log.LogInfo($"Our {h.Npc.NPCKey} is back where it was left.");
            }
        }

        /// <summary>Look at who stays here again now (not in up to 2 s): the map's controller just left.</summary>
        internal static void KeepSoon() => _nextScan = 0f;

        /// <summary>Ours just became someone else's stayer here (handed to the host): keep this one for them.</summary>
        internal static void KeepAs(string uid, NPCCharacter npc)
        {
            if (npc == null || uid == null) return;
            bool runner = !MonsterSync.PuppetMode; // we run this map, or nobody else is here
            if (runner) { _kept[uid] = npc; _keptSince[uid] = Time.unscaledTime; } // (the host's list saying so is on its way)
        }

        /// <summary>A stayer here (ours by the game, or one we keep for another player): shared like a villager.</summary>
        internal static bool IsStay(NPCCharacter n) => n != null && (n.GetComponent<StayCopy>() != null || IsOwnStay(n));

        /// <summary>The map id a follower's scene name stands for (a house map: its owner's copy).</summary>
        /// <summary>A map you get into through a building (a pen): which building is part of where (the game keeps it as the scene key).</summary>
        internal static bool IsBuilt(string scene) => !string.IsNullOrEmpty(scene) && Santhai.npcManger != null && Santhai.npcManger.IsBuildedScene(scene);

        /// <summary>The map id with the building's key for pens: two pens of the same kind are two places.</summary>
        internal static string PenMap(string mapId, string scene, string sceneKey) =>
            IsBuilt(scene) && !string.IsNullOrEmpty(sceneKey) ? mapId + "#" + sceneKey : mapId;

        /// <summary>Where we are, as stayers name it.</summary>
        internal static string HereMap => PenMap(HomeMaps.Current, SceneManager.GetActiveScene().name, Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneKey : "");

        /// <summary>Animals / people left in a pen (scene + building key), everyone's.</summary>
        internal static int StayingIn(string scene, string sceneKey, out string sample)
        {
            sample = null;
            var uids = new HashSet<string>();
            bool built = IsBuilt(scene);
            var nm = Santhai.npcManger;
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && f.SceneStay == scene && (!built || f.SceneKey == sceneKey) && uids.Add(string.IsNullOrEmpty(f.UID) ? "KEY:" + f.NPCKey : f.UID)) sample ??= f.Name;
            foreach (var e in _all.Values)
            {
                if (e.Owner == Me || e.Following || string.IsNullOrEmpty(e.Map)) continue;
                int hash = e.Map.IndexOf('#');
                string where = hash < 0 ? e.Map : e.Map.Substring(0, hash);
                string key = hash < 0 ? "" : e.Map.Substring(hash + 1);
                if (HomeMaps.SceneOf(where, out _) != scene || (built && key != sceneKey)) continue;
                if (uids.Add(e.Uid)) sample ??= e.Name;
            }
            return uids.Count;
        }

        /// <summary>
        /// Ours left in a house map: whose house it really was. The game keeps only the scene ("myhouse"), so left in a
        /// friend's house it would count as our own (they lost it; it stood in ours instead). Kept in our character's
        /// save, written when the game writes our followers (the two always agree, also when the game quits unsaved).
        /// </summary>
        private static readonly Dictionary<string, string> _leftIn = new Dictionary<string, string>();

        private static string LeftInKey(string playerUid) => "SanthaiCoop_LeftIn_" + playerUid;

        [HarmonyPatch]
        private static class LeftInSave
        {
            /// <summary>Our followers are read from the save: where in other houses ours were left, with them.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.OnLoadNPCs))]
            private static void AfterLoad()
            {
                try
                {
                    var pm = Santhai.playerManager;
                    if (pm == null || string.IsNullOrEmpty(pm.PlayerUID)) return;
                    _leftIn.Clear();
                    string v = SaveTool.GetString(LeftInKey(pm.PlayerUID), "");
                    if (string.IsNullOrEmpty(v)) return;
                    foreach (var part in v.Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq > 0 && eq < part.Length - 1) _leftIn[part.Substring(0, eq)] = part.Substring(eq + 1);
                    }
                    Plugin.Log.LogInfo($"Ours left in houses (from our save): {v.Replace(";", " ")}");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Left in houses (load): {e.Message}"); }
            }

            /// <summary>The game writes our followers: which house each one left in a house is in, with them.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.OnSaveNPCs))]
            private static void AfterSave(NPCManager __instance)
            {
                try
                {
                    var pm = Santhai.playerManager;
                    if (pm == null || string.IsNullOrEmpty(pm.PlayerUID) || __instance == null || __instance.FollowerList == null) return;
                    // only ones still in our list and still in that kind of house (called / moved since: not any more)
                    var keep = new List<string>();
                    foreach (var kv in new List<KeyValuePair<string, string>>(_leftIn))
                    {
                        bool still = false;
                        foreach (var f in __instance.FollowerList)
                            if (f != null && (f.UID == kv.Key || (string.IsNullOrEmpty(f.UID) && kv.Key == "KEY:" + f.NPCKey)) && f.SceneStay == HomeMaps.SceneOf(kv.Value, out _)) { still = true; break; }
                        if (still) keep.Add(kv.Key + "=" + kv.Value);
                        else _leftIn.Remove(kv.Key);
                    }
                    string key = LeftInKey(pm.PlayerUID), v = string.Join(";", keep.ToArray());
                    if (v.Length == 0 && !SaveTool.HasKey(key)) return;
                    if (SaveTool.GetString(key, "") == v) return;
                    SaveTool.SetString(key, v);
                    Plugin.Log.LogInfo($"Ours left in houses saved: {(v.Length > 0 ? v.Replace(";", " ") : "(none)")}");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Left in houses (save): {e.Message}"); }
            }
        }

        /// <summary>The game just let one of ours go here (its list now says this scene): remember whose house this is.</summary>
        internal static void LetGoHere(string uid)
        {
            var nm = Santhai.npcManger;
            if (string.IsNullOrEmpty(uid) || nm == null || nm.FollowerList == null) return;
            string scene = SceneManager.GetActiveScene().name;
            foreach (var f in nm.FollowerList)
            {
                if (f == null || f.UID != uid || f.SceneStay != scene) continue;
                // let go outside a house, or playing alone (our own world: our own house)
                if (!CoopFlow.InSharedWorld || !HomeMaps.IsHouseScene(scene)) { _leftIn.Remove(uid); return; }
                _leftIn[uid] = HomeMaps.Current;
                Plugin.Log.LogInfo($"Our {f.NPCKey} left in {HomeMaps.Current}{(HomeMaps.InOthersHouse ? " (someone else's house: it stays there, not in ours)" : "")}.");
                return;
            }
        }

        /// <summary>Where one of ours stays (a house: the one it was left in).</summary>
        private static string OurMap(string uid, NPCFollower f)
        {
            if (f.SceneStay == "Following") return "Following";
            string scene = f.SceneStay;
            if (HomeMaps.IsHouseScene(scene))
            {
                if (_leftIn.TryGetValue(uid, out var m) && HomeMaps.SceneOf(m, out _) == scene) return PenMap(m, scene, f.SceneKey);
            }
            else _leftIn.Remove(uid);
            return PenMap(MapOf(scene, Me), scene, f.SceneKey);
        }

        private static float _nextElsewhere;

        /// <summary>The game puts ours left in "myhouse" into every house of that kind: away from the ones it wasn't left in.</summary>
        private static void HideLeftElsewhere()
        {
            if (_leftIn.Count == 0 || Time.unscaledTime < _nextElsewhere || Santhai.IsLoadingScene || !CoopFlow.InSharedWorld) return;
            _nextElsewhere = Time.unscaledTime + 0.25f;
            if (!HomeMaps.IsHouseScene(SceneManager.GetActiveScene().name)) return;
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (!LeftElsewhere(n)) continue;
                string uid = string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID;
                Plugin.Log.LogInfo($"Our {n.NPCKey} was left in {_leftIn[uid]}, not here ({HomeMaps.Current}): not shown here.");
                VillagerSync.Instance?.Forget(n);
                n.gameObject.SetActive(false);
            }
        }

        /// <summary>One of ours the game put in this house map, but left in another house of the same kind: not here.</summary>
        internal static bool LeftElsewhere(NPCCharacter n)
        {
            if (n == null || n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null || !IsOwnStay(n)) return false;
            string uid = string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID;
            return _leftIn.TryGetValue(uid, out var m) && HomeMaps.SceneOf(m, out _) == SceneManager.GetActiveScene().name && m != HomeMaps.Current;
        }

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
            AnimalSync.CleanList();
            // where ours stand now (if we are in their map)
            _ownHere.Clear();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                if (n != null && n.GetComponent<StayCopy>() == null && n.GetComponent<LiveTarget>() == null && !string.IsNullOrEmpty(n.NPCKey) && !LeftElsewhere(n))
                {
                    string id = string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID;
                    _lastPos[id] = n.transform.position;
                    if (!VillagerSync.IsCopy(n)) _ownHere[id] = n;
                }
            var list = new List<Entry>();
            foreach (var f in nm.FollowerList)
            {
                if (f == null || string.IsNullOrEmpty(f.SceneStay)) continue;
                string uid = string.IsNullOrEmpty(f.UID) ? "KEY:" + f.NPCKey : f.UID; // (a person placed in a map may have none)
                _lastPos.TryGetValue(uid, out var pos);
                list.Add(new Entry { Owner = Me, Uid = uid, Key = f.NPCKey, Name = NameNow(f, uid) ?? "", Map = OurMap(uid, f), Pos = pos, Flags = AnimalSync.FlagsOf(f) });
            }
            var sig = new System.Text.StringBuilder();
            foreach (var e in list) sig.Append(e.Uid).Append(e.Name).Append(e.Map).Append(e.Following ? 0 : Mathf.RoundToInt(e.Pos.x)).Append(e.Following ? 0 : Mathf.RoundToInt(e.Pos.y)).Append('/').Append(e.Flags).Append(';');
            string sg = sig.ToString();
            if (sg == _sentSig && Time.unscaledTime < _nextSend) return;
            _sentSig = sg; _nextSend = Time.unscaledTime + 15f;
            Remember(Me, list);
            if (s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.StayList, s.Me.m_SteamID, out var ms);
            w.Write((ushort)list.Count);
            foreach (var e in list) { w.Write(e.Uid); w.Write(e.Key ?? ""); w.Write(e.Name); w.Write(e.Map); w.Write(e.Pos.x); w.Write(e.Pos.y); w.Write(e.Flags); }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static readonly Dictionary<string, NPCCharacter> _ownHere = new Dictionary<string, NPCCharacter>();

        /// <summary>
        /// Our pet's name as it is now: the game's rename changes the pet itself, and its follower record keeps the
        /// old name until it is added again (called to follow). The record takes the new one (it saves with it too).
        /// </summary>
        private static string NameNow(NPCFollower f, string uid)
        {
            if (QuestPeople.IsQuestPerson(f.NPCKey)) return f.Name;
            var n = f.NpcCharacter;
            if (n == null || n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null || VillagerSync.IsCopy(n)) _ownHere.TryGetValue(uid, out n);
            // ours kept out of sight (someone else runs the map: we see their copy) keeps whatever name it had
            if (n != null && !n.gameObject.activeInHierarchy) return f.Name;
            // a pet just placed has the kind's own name until the game loads the one we gave it: not a rename
            var kind = n != null ? PrefabCache.Get(f.NPCKey) : null;
            if (kind != null && n.Name == kind.Name) return f.Name;
            if (n != null && !string.IsNullOrEmpty(n.Name) && n.Name != f.Name)
            {
                Plugin.Log.LogInfo($"Our {f.NPCKey} is called '{n.Name}' now (was '{f.Name}'): the others hear it.");
                f.Name = n.Name;
            }
            return f.Name;
        }

        private static void Remember(ulong owner, List<Entry> list)
        {
            var drop = new List<string>();
            foreach (var kv in _all) if (kv.Value.Owner == owner) drop.Add(kv.Key);
            bool renamed = false;
            foreach (var e in list)
                if (_all.TryGetValue(K(owner, e.Uid), out var old) && old.Name != e.Name)
                {
                    renamed = true;
                    if (owner != Me) Plugin.Log.LogInfo($"{(S != null ? S.InGameName(owner) : "?")}'s {e.Key} is called '{e.Name}' now (was '{old.Name}').");
                }
            foreach (var k in drop) _all.Remove(k);
            foreach (var e in list) _all[K(owner, e.Uid)] = e;
            if (renamed) OwnerTag.Renamed(owner);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                int n = r.ReadUInt16();
                var list = new List<Entry>();
                for (int i = 0; i < n; i++)
                    list.Add(new Entry { Owner = owner, Uid = r.ReadString(), Key = r.ReadString(), Name = r.ReadString(), Map = r.ReadString(), Pos = new Vector2(r.ReadSingle(), r.ReadSingle()), Flags = r.ReadByte() });
                Remember(owner, list);
                foreach (var e in list) AnimalSync.SetFlags(owner, e.Uid, e.Flags);
                var sig = new System.Text.StringBuilder();
                foreach (var e in list) if (!e.Following) sig.Append(e.Key).Append('@').Append(e.Map).Append('(').Append(e.Uid.Length > 5 ? e.Uid.Substring(e.Uid.Length - 5) : e.Uid).Append(") ");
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
        private static readonly Dictionary<string, float> _keptSince = new Dictionary<string, float>();
        private static readonly Dictionary<ulong, string> _heardSig = new Dictionary<ulong, string>();
        private static readonly HashSet<string> _noPrefabLogged = new HashSet<string>();
        private static int _keptScene = -1;

        private static readonly Dictionary<string, bool> _sharedKind = new Dictionary<string, bool>();

        /// <summary>A farm animal kind (everyone's).</summary>
        private static bool SharedKind(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (_sharedKind.TryGetValue(key, out bool v)) return v;
            var r = Santhai.npcManger != null ? Santhai.npcManger.FindNPCObjectResourceByKey(key) : null;
            if (r == null) return false; // (not loaded yet: ask again later)
            return _sharedKind[key] = r.CanFarm;
        }

        private static void Keep()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _keptScene) { _keptScene = scene.handle; _kept.Clear(); _keptSince.Clear(); }
            bool runner = !MonsterSync.PuppetMode; // we run this map, or nobody else is here
            string map = HereMap;
            var want = new Dictionary<string, Entry>();
            if (runner)
                foreach (var e in _all.Values)
                {
                    if (e.Owner == Me || e.Map != map || AnimalSync.RecentlyDead(e.Uid)) continue;
                    if (SpouseShare.Hides(e.Key, e.Owner)) continue; // one Chef J / Chin in the world: only its holder's
                    // A farm animal is one animal whoever has it (handed around: the same id); someone's pet or person
                    // is theirs alone - two players' white bears can have the same id (the quest's one).
                    bool shared = SharedKind(e.Key);
                    if (shared && OwnHas(e.Uid)) continue;
                    if (shared) { HolderOf(e.Uid, out bool fol); if (fol) continue; } // following someone (their list says): not left here
                    string k = shared ? e.Uid : e.Uid + "@" + e.Owner;
                    if (_liveNow.TryGetValue(k, out var live) && live != null) continue; // following someone: shown live
                    if (!want.ContainsKey(k) || e.Owner == HostId) want[k] = e;
                }
            // gone (picked up again by their owner, someone else runs the map now)
            var drop = new List<string>();
            foreach (var kv in _kept)
                if (kv.Value == null || (!want.ContainsKey(kv.Key) && !(_keptSince.TryGetValue(kv.Key, out float since) && Time.unscaledTime - since < 6f))) drop.Add(kv.Key);
            foreach (var k in drop)
            {
                var gone = _kept[k];
                if (gone != null)
                {
                    Plugin.Log.LogInfo($"No longer keeping {gone.NPCKey} ({k}) here: " +
                                       (!runner ? "someone else runs this map now" : "its owner's list doesn't have it staying here any more (called / handed / gone)") + ".");
                    Object.Destroy(gone.gameObject);
                }
                _kept.Remove(k);
            }
            foreach (var kv in want)
            {
                string uid = kv.Key; // (kept under this: the id, and whose for a pet / person)
                var e = kv.Value;
                if (_kept.TryGetValue(uid, out var have))
                {
                    // handed from one player to another (a farm animal): same animal, whose it is now
                    var sc = have.GetComponent<StayCopy>();
                    if (sc != null && sc.Owner != e.Owner) { sc.Owner = e.Owner; var t0 = OwnerTag.Put(have.gameObject, e.Owner); if (t0 != null) t0.Uid = e.Uid; }
                    continue;
                }
                // one standing here for it already (left by a handover while someone else ran the map): that one, not a second
                NPCCharacter standing = null;
                foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true))
                {
                    var c0 = n != null ? n.GetComponent<StayCopy>() : null;
                    if (c0 == null || n.gameObject.scene != scene || c0.Uid != e.Uid || (!SharedKind(e.Key) && c0.Owner != e.Owner)) continue;
                    if (VillagerSync.IsCopy(n) || _kept.ContainsValue(n)) continue;
                    standing = n; break;
                }
                if (standing != null)
                {
                    VillagerSync.Instance?.Forget(standing);
                    if (!standing.gameObject.activeSelf) standing.gameObject.SetActive(true);
                    var c1 = standing.GetComponent<StayCopy>();
                    if (c1.Owner != e.Owner) { c1.Owner = e.Owner; var t1 = OwnerTag.Put(standing.gameObject, e.Owner); if (t1 != null) t1.Uid = e.Uid; }
                    _kept[uid] = standing;
                    Plugin.Log.LogInfo($"Keeping {S?.NameOf(new Steamworks.CSteamID(e.Owner))}'s {e.Key} '{e.Name}' in {map}: the one already standing here.");
                    continue;
                }
                var prefab = Santhai.npcManger != null ? Santhai.npcManger.FindNPCObjectResourceByKey(e.Key) : null;
                if (prefab == null) { var t = GameTemplates.Find(e.Key); if (t != null) prefab = t.GetComponent<NPCCharacter>(); }
                if (prefab == null) { if (_noPrefabLogged.Add(e.Key)) Plugin.Log.LogInfo($"Can't keep {e.Key} here: no prefab of it on this machine."); continue; }
                Vector3 at = e.Pos != Vector2.zero ? (Vector3)e.Pos : (Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.transform.position : Vector3.zero);
                var npc = Object.Instantiate(prefab, at, Quaternion.identity);
                npc.UID = e.Uid; npc.Name = e.Name; npc.SceneStay = SceneManager.GetActiveScene().name;
                npc.CanSaveData = false; // never into our own save
                var tag = npc.gameObject.AddComponent<StayCopy>();
                tag.Owner = e.Owner; tag.Uid = e.Uid;
                var ot = OwnerTag.Put(npc.gameObject, e.Owner);
                if (ot != null) ot.Uid = e.Uid;
                MarkNotOurs(npc, e.Owner);
                _kept[uid] = npc;
                Plugin.Log.LogInfo($"Keeping {S?.NameOf(new Steamworks.CSteamID(e.Owner))}'s {e.Key} '{e.Name}' in {map} (left here by them).");
            }
            // left standing here for someone and not theirs here any more (called / handed / following them): it goes
            if (runner)
                foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true))
                {
                    var c2 = n != null ? n.GetComponent<StayCopy>() : null;
                    if (c2 == null || n.gameObject.scene != scene || _kept.ContainsValue(n) || VillagerSync.IsCopy(n) || n.GetComponent<LiveTarget>() != null) continue;
                    Plugin.Log.LogInfo($"{n.NPCKey} ({c2.Uid}) left standing here for {S?.NameOf(new Steamworks.CSteamID(c2.Owner))} isn't staying here any more: it goes.");
                    VillagerSync.Instance?.Forget(n);
                    Object.Destroy(n.gameObject);
                }
        }

        /// <summary>Our own stayers and followers here get our name too (everyone sees the same: "name ของ us").</summary>
        private static void TagOwn()
        {
            var scene = SceneManager.GetActiveScene();
            var nm = Santhai.npcManger;
            var following = new HashSet<string>();
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList) if (f != null && f.SceneStay == "Following" && !string.IsNullOrEmpty(f.UID)) following.Add(f.UID);
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.gameObject.scene != scene || n.GetComponent<OwnerTag>() != null) continue;
                if (n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null || VillagerSync.IsCopy(n)) continue;
                if (AnimalSync.IsShared(n)) continue; // a farm animal: everyone's
                bool mine = IsOwnStay(n) || (!string.IsNullOrEmpty(n.UID) && following.Contains(n.UID));
                if (!mine) continue;
                var t = OwnerTag.Put(n.gameObject, Me);
                if (t != null && string.IsNullOrEmpty(t.Uid)) t.Uid = n.UID;
            }
        }

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _all.Clear(); _kept.Clear(); _liveNow.Clear(); _sentSig = null; return; }
            if (CoopFlow.InSharedWorld) NativeWatch.Tick();
            QuestPeople.Tick();
            SpouseShare.Tick();
            Marriage.Tick();
            if (_hiddenForLive.Count > 0) RestoreHidden();
            HideLeftElsewhere();
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 2f;
            SendOurs();
            if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) { Keep(); TagOwn(); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>
            /// Calling a pet / follower / farm animal that is someone else's:
            ///  - following someone: can't ("... is following ...").
            ///  - a farm animal (everyone's) left in a map: it is handed to us by whoever has it, then follows us.
            ///  - someone's pet or person left in a map: only its owner calls it.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.AddNPC))]
            private static bool BeforeAdd(NPCCharacter newNpc, string sceneStay, string sceneStayUID)
            {
                try
                {
                    if (newNpc == null || !CoopFlow.InSharedWorld) return true;
                    ulong owner = 0; string uid = null; bool live = false;
                    var tag = newNpc.GetComponent<OwnerTag>();
                    if (tag != null) { owner = tag.Owner; uid = tag.Uid; }
                    var sc = newNpc.GetComponent<StayCopy>();
                    if (sc != null) { owner = sc.Owner; uid = sc.Uid; }
                    var lt = newNpc.GetComponent<LiveTarget>();
                    if (lt != null) { owner = lt.Owner; live = true; }
                    if (owner == 0 || owner == Me)
                    {
                        bool copy = sc != null || VillagerSync.IsCopy(newNpc);
                        // ours, through the copy standing here for it (the map's controller keeps it): our list's own
                        // entry - a copy made from the game's prefab has no id, the game would add a second animal
                        if (copy && !live && !string.IsNullOrEmpty(uid) && !uid.StartsWith("KEY:") && newNpc.UID != uid)
                        {
                            Plugin.Log.LogInfo($"Our {newNpc.NPCKey} through the copy of it here ('{newNpc.UID}'): our list's one ({uid}), not a second.");
                            newNpc.UID = uid;
                        }
                        else if (copy && string.IsNullOrEmpty(uid) && AnimalSync.IsShared(newNpc))
                        {
                            Plugin.Log.LogInfo($"Not adding {newNpc.NPCKey} to our list: a copy that stands for no animal of ours (it would be one more).");
                            return false;
                        }
                        var nm = Santhai.npcManger;
                        if (nm != null && nm.FollowerList != null && AnimalSync.IsShared(newNpc))
                        {
                            bool have = false;
                            foreach (var f in nm.FollowerList) if (f != null && f.UID == newNpc.UID) { have = true; break; }
                            if (!have)
                                Plugin.Log.LogInfo($"New in our list: {newNpc.NPCKey} '{newNpc.Name}' ({(string.IsNullOrEmpty(newNpc.UID) ? "no id" : newNpc.UID)}) as {sceneStay}" +
                                                   $"{(copy ? " (from a copy)" : "")}{(tag != null ? " tag " + tag.Uid : "")}.");
                        }
                        return true;
                    }
                    // one Chef J / Chin in the world: the holder's one becomes ours (our wedding takes it; called: if it may come)
                    if (SpouseShare.On(newNpc.NPCKey)) return SpouseShare.AddingCopy(newNpc, owner, live, sceneStay, sceneStayUID);
                    // our wedding adds every Chef J / Chin standing here to our list: someone else's one stays theirs (quietly)
                    if (Santhai.Wedding) { Plugin.Log.LogInfo($"Our wedding: {newNpc.NPCKey} of another player here stays theirs."); return false; }
                    string who = S != null ? S.InGameName(owner) : "?";
                    string name = Lang.Npc(newNpc, NameOf(owner, uid));
                    if (!live && !string.IsNullOrEmpty(uid) && AnimalSync.IsShared(newNpc)) { HolderOf(uid, out bool fol); live = fol; }
                    if (live)
                    {
                        Santhai.AddActionText(Lang.T($"{name}กำลังติดตาม{who}อยู่", $"{name} is following {who}"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                        Plugin.Log.LogInfo($"Calling {newNpc.NPCKey}: it follows {who}.");
                        return false;
                    }
                    if (AnimalSync.IsShared(newNpc) && !string.IsNullOrEmpty(uid))
                    {
                        AnimalSync.RequestTake(newNpc, owner, uid, ride: false);
                        return false;
                    }
                    Santhai.AddActionText(Lang.T($"{name} เป็นของ {who} - เรียกได้แค่เจ้าของ", $"{name} is {who}'s. Only the owner can call it"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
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
        public string Uid; // which of theirs (their follower list's id), when known
        public Color Tint;
        private string _label;
        private float _labelAt = -1f;

        /// <summary>
        /// What shows above its head: a farm animal is everyone's (nothing); a pet its name (as its owner named it);
        /// a person "(name)ของ(owner's character)".
        /// </summary>
        internal string Label
        {
            get
            {
                if (Time.unscaledTime < _labelAt) return _label;
                _labelAt = Time.unscaledTime + 1f;
                var n = GetComponent<NPCCharacter>();
                var s = CoopSession.Instance;
                string who = s != null ? s.InGameName(Owner) : Owner.ToString();
                if (n != null && AnimalSync.IsShared(n)) return _label = null;
                string name = n != null ? Lang.Npc(n, StaySync.NameOf(Owner, Uid)) : StaySync.NameOf(Owner, Uid);
                // a pet (the dog): just the name its owner gave it, no owner's name
                if (n != null && !QuestPeople.IsQuestPerson(n.NPCKey)) return _label = string.IsNullOrEmpty(name) ? null : name;
                if (string.IsNullOrEmpty(name)) return _label = who;
                return _label = Lang.T(name + " ของ " + who, who + "'s " + name);
            }
        }

        private InteractiveTrigger _trig;
        private float _trigLook = -1f;

        /// <summary>
        /// Its name under its feet (the game's own label, shown when we stand near it) says whose it is - not a second
        /// name above its head.
        /// </summary>
        private void Update()
        {
            if (_trig == null && Time.unscaledTime >= _trigLook)
            {
                _trigLook = Time.unscaledTime + 1f;
                _trig = GetComponentInChildren<InteractiveTrigger>(true);
            }
            var gi = _trig != null ? _trig.ActiveTrigger : null;
            if (gi == null || gi.ShowOnlyHeader) return;
            string l = Label;
            if (!string.IsNullOrEmpty(l) && gi.TextShow != l) gi.TextShow = l;
        }
        internal static readonly List<OwnerTag> All = new List<OwnerTag>();

        /// <summary>The game puts a name where the thing is touched (the dog: the middle of its body); the dog's goes to its feet.</summary>
        [HarmonyPatch]
        private static class LabelPatch
        {
            private const float Lift = 0.1f;

            [HarmonyPostfix, HarmonyPatch(typeof(GUIInteractive), nameof(GUIInteractive.LateUpdate))]
            private static void AfterPlace(GUIInteractive __instance)
            {
                try
                {
                    if (__instance == null || __instance.NameText == null || __instance.Trigger == null || __instance.ShowOnlyHeader) return;
                    var tag = __instance.Trigger.GetComponentInParent<OwnerTag>();
                    if (tag == null || !tag.IsPet) return;
                    var t = __instance.NameText.transform;
                    var p = t.position;
                    float y = tag.FeetY() + Lift;
                    if (Mathf.Abs(p.y - y) > 0.001f) t.position = new Vector3(p.x, y, p.z);
                }
                catch { }
            }
        }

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
            t._labelAt = -1f;
            t.Tint = Palette[(int)(owner % (ulong)Palette.Length)]; // the name's colour (the look itself stays as it is)
            return t;
        }

        /// <summary>
        /// Its owner renamed one: the name under its feet and the copy's own name (the game's texts use it) now, not
        /// at the next look.
        /// </summary>
        internal static void Renamed(ulong owner)
        {
            foreach (var t in All)
            {
                if (t == null || t.Owner != owner) continue;
                t._labelAt = -1f;
                var n = t.GetComponent<NPCCharacter>();
                if (n == null || string.IsNullOrEmpty(t.Uid) || QuestPeople.IsQuestPerson(n.NPCKey) || AnimalSync.IsShared(n)) continue;
                string name = StaySync.NameOf(owner, t.Uid);
                if (!string.IsNullOrEmpty(name) && n.Name != name) n.Name = name;
            }
        }

        private Collider2D _body;
        private SpriteRenderer[] _sprites;
        private int _isPet = -1;

        /// <summary>A pet (the dog): not a person who follows, not a farm animal.</summary>
        internal bool IsPet
        {
            get
            {
                if (_isPet < 0)
                {
                    var n = GetComponent<NPCCharacter>();
                    _isPet = n != null && !QuestPeople.IsQuestPerson(n.NPCKey) && !AnimalSync.IsShared(n) ? 1 : 0;
                }
                return _isPet == 1;
            }
        }

        /// <summary>Where its feet are now (the bottom of its body, or of its picture when the body is off).</summary>
        internal float FeetY()
        {
            if (_body == null || !_body.enabled)
            {
                _body = null;
                foreach (var c in GetComponents<Collider2D>()) if (c != null && c.enabled && !c.isTrigger) { _body = c; break; }
            }
            if (_body != null) return _body.bounds.min.y;
            if (_sprites == null) _sprites = GetComponentsInChildren<SpriteRenderer>(true);
            float y = float.MaxValue;
            foreach (var r in _sprites) if (r != null && r.enabled && r.gameObject.activeInHierarchy && r.sprite != null) y = Mathf.Min(y, r.bounds.min.y);
            return y < float.MaxValue ? y : transform.position.y;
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
            Plugin.Log.LogInfo($"Quest people in {sc.name}: here {(sb.Length > 0 ? sb.ToString() : "(none)")}| in our followers list: {(list.Length > 0 ? list.ToString() : "(none)")}| off-hours now: {(hours.Length > 0 ? hours.ToString() : "(none)")} | leaving followers here: {DropRules.Here()}");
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
                string w = why.ToString();
                // our own doing (one Chef J / Shino in the world, the map's controller's villagers): not a problem
                if (w.Contains("SanthaiCoop.")) Plugin.Log.LogInfo($"Quest person {Key} ({name}) hidden here by the mod after {Time.timeSinceLevelLoad:0.0}s: {w}");
                else Plugin.Log.LogWarning($"Quest person {Key} ({name}) switched off here after {Time.timeSinceLevelLoad:0.0}s: {w}");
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
