using System.Collections.Generic;
using System.IO;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Chef J and Chin when the world is set to "one each in the world" (the create-page box "คู่แต่งงานซ้ำกันได้" not
    /// ticked; worlds made before the setting have it ticked: each player has their own, see <see cref="QuestPeople"/>):
    ///  - one of each in the world: the one with the player who has it now (the holder) - everyone else's own one and
    ///    the village's own one are kept out of every map meanwhile;
    ///  - relationships stay each player's own (their save); anyone may talk to it where it is;
    ///  - calling it to follow: anyone whose game offers it, unless it follows someone now or is married to someone else
    ///    (then only its spouse);
    ///  - a wedding takes it whoever had it: the one married to it before is unmarried and must propose again;
    ///  - one palm garden for everyone.
    /// The host keeps who has it / who married it (in the world's folder) and tells everyone.
    /// </summary>
    internal static class SpouseShare
    {
        internal static readonly string[] Keys = { "JAY", "CHIN" };
        private const string LobbyKey = "spousecopies";
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>The world's setting: each player marries their own Chef J / Chin (true) or there's one of each (false).</summary>
        internal static bool Copies
        {
            get
            {
                var s = S;
                if (s == null || !s.InLobby) return true;
                if (s.IsHost) return MpWorlds.CurrentWorld == null || MpWorlds.CurrentWorld.SpouseCopies;
                return SteamMatchmaking.GetLobbyData(s.Lobby, LobbyKey) != "0";
            }
        }

        internal static bool IsKey(string key) => key == "JAY" || key == "CHIN";
        /// <summary>This one is one in the world right now (the setting, playing together).</summary>
        internal static bool On(string key) => IsKey(key) && CoopFlow.InSharedSession && !Copies;

        private class State { public ulong Holder, Spouse; public int Seq; }
        private static readonly Dictionary<string, State> _st = new Dictionary<string, State> { ["JAY"] = new State(), ["CHIN"] = new State() };
        private static readonly Dictionary<string, int> _missing = new Dictionary<string, int>();
        private static readonly Dictionary<string, int> _notWed = new Dictionary<string, int>();
        private static bool _known;      // host: read from the world's file; friend: heard from the host
        private static string _loadedFor;
        private static string _lobbyValue;
        private static float _next, _nextSend;
        private static readonly Dictionary<string, float> _awaySince = new Dictionary<string, float>();

        internal static ulong HolderOf(string key) => _st.TryGetValue(key, out var s) ? s.Holder : 0;
        /// <summary>One spouse each, the world's record known, and another player is married to it.</summary>
        internal static bool MarriedToOther(string key) => On(key) && _known && _st.TryGetValue(key, out var s) && s.Spouse != 0 && s.Spouse != Me;

        /// <summary>One spouse each and it is married to another player right now (we are about to marry it away).</summary>
        internal static bool TakenFromSomeone(string key) => On(key) && _st.TryGetValue(key, out var s) && s.Spouse != 0 && s.Spouse != Me;

        /// <summary>The in-game name of the player married to it now (whom we are taking it from), or null.</summary>
        internal static string TakenFromName(string key) => TakenFromSomeone(key) ? Who(_st[key].Spouse) : null;

        internal static ulong SpouseOf(string key) => _st.TryGetValue(key, out var s) ? s.Spouse : 0;

        /// <summary>A Chef J / Chin of this player (0: the map's own) isn't shown: only the holder's one is.</summary>
        internal static bool Hides(string key, ulong owner) => On(key) && _known && HolderOf(key) != 0 && owner != HolderOf(key);

        private static string WedEvent(string key) => key == "JAY" ? "WEDDED" : "WEDDEDCHIN";
        private static string Who(ulong id) => id == 0 ? "-" : S != null ? S.InGameName(id) : id.ToString();

        private static string NameOf(string key)
        {
            var d = Santhai.npcManger != null ? Santhai.npcManger.GetNPCData(key) : null;
            if (d == null) return key == "JAY" ? Lang.T("เชฟเจ", "Chef J") : key == "CHIN" ? Lang.T("ชีโน่", "Shino") : key;
            return Santhai.Language == Santhai.GameLanguage.TH || string.IsNullOrEmpty(d.NameENG) ? d.Name : d.NameENG;
        }

        private static void Tell(string text, float secs = 5f)
        {
            Santhai.ShowText(text, secs);
            Santhai.AddActionText(text, Santhai.gameData != null ? Santhai.gameData.LoveIcon : null, "coopspouse", secs + 1f, permanence: false);
            CoopChat.Instance?.System(text);
        }

        private static void Warn(string text) =>
            Santhai.AddActionText(text, Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);

        internal static string DebugState
        {
            get
            {
                if (!CoopFlow.InSharedSession) return Lang.T("โหมดคู่แต่งงาน: (ยังไม่ได้เล่นด้วยกัน)", "Spouse mode: (not playing together)");
                if (Copies) return Lang.T("โหมดคู่แต่งงาน: ซ้ำกันได้ (คนละตัว)", "Spouse mode: one each per player");
                var sb = new System.Text.StringBuilder(Lang.T("โหมดคู่แต่งงาน: ตัวเดียวทั้งโลก", "Spouse mode: one for the whole world") + (_known ? "" : Lang.T(" (ยังไม่ได้ข้อมูลจาก host)", " (no data from the host yet)")));
                foreach (var k in Keys)
                    sb.Append(" | ").Append(NameOf(k)).Append(Lang.T(": อยู่กับ ", ": with ")).Append(Who(HolderOf(k))).Append(Lang.T(", คู่ ", ", spouse ")).Append(Who(SpouseOf(k)));
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ the host's record

        private static string FileOf(string world) => Path.Combine(MpWorlds.WorldDir(world), "spouses.txt");

        private static void Load(string world)
        {
            foreach (var s in _st.Values) { s.Holder = 0; s.Spouse = 0; s.Seq = 0; }
            try
            {
                string f = FileOf(world);
                if (File.Exists(f))
                    foreach (var line in File.ReadAllLines(f))
                    {
                        var p = line.Split('\t');
                        if (p.Length < 4 || !_st.TryGetValue(p[0], out var s)) continue;
                        ulong.TryParse(p[1], out s.Holder); ulong.TryParse(p[2], out s.Spouse); int.TryParse(p[3], out s.Seq);
                    }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Spouses: could not read: {e.Message}"); }
            Plugin.Log.LogInfo($"Spouses in this world (one each): {Summary()}");
        }

        private static void Save()
        {
            var s = S;
            if (s == null || !s.IsHost || MpWorlds.CurrentWorld == null) return;
            try
            {
                string f = FileOf(MpWorlds.CurrentWorld.Uid);
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                var lines = new List<string>();
                foreach (var kv in _st) lines.Add($"{kv.Key}\t{kv.Value.Holder}\t{kv.Value.Spouse}\t{kv.Value.Seq}");
                File.WriteAllLines(f, lines.ToArray());
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Spouses: could not write: {e.Message}"); }
        }

        private static string Summary()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _st) sb.Append(kv.Key).Append(": with ").Append(Who(kv.Value.Holder)).Append(", married to ").Append(Who(kv.Value.Spouse)).Append(" (#").Append(kv.Value.Seq).Append(")  ");
            return sb.ToString();
        }

        /// <summary>Who has it / who married it changes (from us): everyone hears it, the host writes it down.</summary>
        private static void Set(string key, ulong holder, ulong spouse, string why)
        {
            var st = _st[key];
            if (st.Holder == holder && st.Spouse == spouse) return;
            if (st.Holder != holder) _movedAt[key] = Time.unscaledTime;
            st.Holder = holder; st.Spouse = spouse; st.Seq++;
            Plugin.Log.LogInfo($"{key} now with {Who(holder)}, married to {Who(spouse)} ({why}).");
            Send(key);
            Save();
        }

        private static void Send(string key)
        {
            var s = S;
            if (s == null || !s.InLobby || s.Peers.Count == 0) return;
            var st = _st[key];
            using var w = Protocol.BeginOwned(MsgType.SpouseState, s.Me.m_SteamID, out var ms);
            w.Write(key); w.Write(st.Holder); w.Write(st.Spouse); w.Write(st.Seq);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string key = r.ReadString(); ulong holder = r.ReadUInt64(), spouse = r.ReadUInt64(); int seq = r.ReadInt32();
                var s = S;
                if (s == null || !_st.TryGetValue(key, out var st)) return;
                bool fromHost = owner == s.HostId.m_SteamID;
                if (fromHost && !s.IsHost) _known = true;
                // newer wins; the host's word settles two at once
                if (!(seq > st.Seq || (fromHost && seq == st.Seq))) return;
                if (st.Holder == holder && st.Spouse == spouse) { st.Seq = seq; return; }
                ulong wasHolder = st.Holder;
                if (wasHolder != holder) _movedAt[key] = Time.unscaledTime;
                st.Holder = holder; st.Spouse = spouse; st.Seq = seq;
                Plugin.Log.LogInfo($"{key} now with {Who(holder)}, married to {Who(spouse)} (from {Who(owner)}).");
                if (s.IsHost) Save();
                if (wasHolder == Me && holder != Me && holder != 0 && CoopFlow.InSharedSession)
                    Tell(Lang.T($"{NameOf(key)} ไปอยู่กับ {Who(holder)} แล้ว", $"{NameOf(key)} is with {Who(holder)} now"));
                _next = 0f; // act on it now
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse state: {e.Message}"); }
        }

        // ------------------------------------------------------------------ every half second

        private static NPCFollower Ours(string key)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null) return null;
            foreach (var f in nm.FollowerList) if (f != null && f.NPCKey == key) return f;
            return null;
        }

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _known = false; _loadedFor = null; _lobbyValue = null; return; }
            if (s.IsHost)
            {
                if (s.Lobby.IsValid())
                {
                    string v = Copies ? "1" : "0";
                    if (v != _lobbyValue) { _lobbyValue = v; SteamMatchmaking.SetLobbyData(s.Lobby, LobbyKey, v); }
                }
                string world = MpWorlds.CurrentWorld != null ? MpWorlds.CurrentWorld.Uid : null;
                if (world != _loadedFor) { _loadedFor = world; if (world != null) { Load(world); _known = true; } else _known = false; }
                if (_known && !Copies && s.Peers.Count > 0 && Time.unscaledTime >= _nextSend)
                {
                    _nextSend = Time.unscaledTime + 5f;
                    foreach (var k in Keys) Send(k);
                }
                // the one who had it left the game (not married to it): it goes home - anyone may call it from there
                if (_known && !Copies)
                    foreach (var k in Keys)
                    {
                        var st = _st[k];
                        bool away = st.Holder != 0 && st.Holder != Me && st.Spouse != st.Holder && !s.Peers.ContainsKey(st.Holder);
                        if (!away) { _awaySince.Remove(k); continue; }
                        if (!_awaySince.TryGetValue(k, out float since)) { _awaySince[k] = Time.unscaledTime; continue; }
                        if (Time.unscaledTime - since < 30f) continue;
                        _awaySince.Remove(k);
                        Set(k, 0, st.Spouse, $"{Who(st.Holder)} left the game with it (not married to it): it goes home");
                    }
            }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            if (Copies || !_known || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            var pm = Santhai.playerManager; var nm = Santhai.npcManger;
            if (pm == null || pm.Player == null || nm == null || nm.FollowerList == null) return;
            _here = null;
            BringBack();
            foreach (var key in Keys)
            {
                var st = _st[key];
                bool wed = pm.IsEvented(WedEvent(key));
                // married to it in our save, but someone else married it since: we lost it
                if (wed && st.Spouse != 0 && st.Spouse != Me) Unwed(key, st.Spouse);
                else if (wed && st.Spouse == 0) Set(key, Me, Me, "our save has us married to it");
                // the world has us as its spouse but our save doesn't (the wedding undone here): not married
                if (!wed && st.Spouse == Me)
                {
                    _notWed.TryGetValue(key, out int n);
                    if (++n >= 3) { n = 0; Set(key, st.Holder, 0, "our save has us not married to it"); }
                    _notWed[key] = n;
                }
                else _notWed[key] = 0;
                var ours = Ours(key);
                if (st.Holder == 0 && ours != null)
                {
                    if (st.Spouse == 0 || st.Spouse == Me) Set(key, Me, st.Spouse, $"in our list as '{ours.SceneStay}'");
                    else RemoveOurs(key, ours, $"married to {Who(st.Spouse)}");
                }
                else if (st.Holder == Me && ours == null)
                {
                    _missing.TryGetValue(key, out int m);
                    if (++m >= 3) { m = 0; Set(key, 0, st.Spouse, "not in our list any more (gone home for the night)"); }
                    _missing[key] = m;
                }
                else if (st.Holder != 0 && st.Holder != Me && ours != null) RemoveOurs(key, ours, $"it is with {Who(st.Holder)} now");
                if (st.Holder != Me) _missing[key] = 0;
                if (st.Holder != 0) KeepOnlyHolders(key, st.Holder);
                else HideFormerOurs(key, st.Spouse);
                if (st.Holder == Me) _formerOurs.RemoveWhere(f => f == null || f.NPCKey == key);
            }
        }

        /// <summary>The holder's one is the only one: ours / the map's own one here goes.</summary>
        private static NPCCharacter[] _here;
        /// <summary>When each one last went to another player (from anyone's word).</summary>
        private static readonly Dictionary<string, float> _movedAt = new Dictionary<string, float>();
        private static readonly HashSet<string> _swapLogged = new HashSet<string>();

        /// <summary>
        /// It just went to a player standing here and their one (following them) has not shown here yet: ours stays
        /// until it does (or 8 s), so it doesn't vanish and come back as theirs.
        /// </summary>
        private static bool WaitForTheirs(string key, ulong holder)
        {
            if (holder == Me || holder == 0) return false;
            if (!_movedAt.TryGetValue(key, out float at) || Time.unscaledTime - at > 8f) return false;
            if (PlayerSync.Instance == null || PlayerSync.Instance.AvatarRoot(holder) == null) return false; // not here
            foreach (var n in _here)
            {
                if (n == null || n.NPCKey != key || !n.gameObject.activeInHierarchy) continue;
                var lt = n.GetComponent<LiveTarget>();
                if (lt != null && lt.Owner == holder) return false; // theirs is here: swap now
            }
            if (_swapLogged.Add(key)) Plugin.Log.LogInfo($"{key} went to {Who(holder)} standing here: ours stays until theirs shows (no vanish and back).");
            return true;
        }
        private static readonly List<NPCCharacter> _keptOut = new List<NPCCharacter>();
        /// <summary>
        /// Kept out ones that were ours (our follower standing here when someone else got it): back only if it is ours
        /// again. When nobody has it, the world's one is wherever the game's routine puts it (its shop...), not this
        /// one of ours (it showed again at our house when its new spouse let it go in its shop).
        /// </summary>
        private static readonly HashSet<NPCCharacter> _keptOutOurs = new HashSet<NPCCharacter>();
        /// <summary>
        /// Bodies here that were our follower when we lost it (married to someone else). Not the map's own (the game's
        /// shop-hours switch doesn't list them): they only stood here because they were ours. Gone, back only if ours
        /// again (before: it counted as the map's own once out of our list, and came back at our house when nobody had it).
        /// </summary>
        private static readonly HashSet<NPCCharacter> _formerOurs = new HashSet<NPCCharacter>();

        /// <summary>One of the map's own, under the game's shop-hours switch (or taken off it by us).</summary>
        private static bool Scheduled(NPCCharacter n)
        {
            if (_offSchedule.ContainsKey(n)) return true;
            foreach (var ot in Object.FindObjectsOfType<ObjectOnTime>())
                if (ot != null && ot.ObjectNPC != null && System.Array.IndexOf(ot.ObjectNPC, n) >= 0) return true;
            return false;
        }

        /// <summary>We lost it: our follower's body here (not someone's copy, not the map's own) is a leftover now.</summary>
        private static void MarkFormerOurs(string key)
        {
            var scene = SceneManager.GetActiveScene();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.NPCKey != key || n.gameObject.scene != scene) continue;
                if (n.GetComponent<LiveTarget>() != null || VillagerSync.IsCopy(n) || n.GetComponent<StayCopy>() != null) continue;
                if (Marriage.OthersOwner(n) != 0) continue;
                var t = n.GetComponent<OwnerTag>();
                if (t != null && t.Owner != Me) continue;
                if (Scheduled(n)) continue;
                if (_formerOurs.Add(n)) Plugin.Log.LogInfo($"{key} here ({n.name}) was our follower: not shown once someone else has it or nobody does.");
            }
        }

        /// <summary>Nobody has it with them: our old follower's body here goes (the world's one is at its own place).</summary>
        private static void HideFormerOurs(string key, ulong spouse)
        {
            if (_formerOurs.Count == 0) return;
            foreach (var n in new List<NPCCharacter>(_formerOurs))
            {
                if (n == null) { _formerOurs.Remove(n); continue; }
                if (n.NPCKey != key || !n.gameObject.activeSelf) continue;
                VillagerSync.Instance?.Forget(n);
                n.gameObject.SetActive(false);
                if (!_keptOut.Contains(n)) _keptOut.Add(n);
                _keptOutOurs.Add(n);
                Plugin.Log.LogInfo($"{key} here (was ours) goes: married to {Who(spouse)}, nobody has it with them now (it is at its own place).");
            }
        }
        /// <summary>The game's time-of-day switches (ObjectOnTime) we took a kept-out one off: it turns them on every frame in shop hours.</summary>
        private static readonly Dictionary<NPCCharacter, List<ObjectOnTime>> _offSchedule = new Dictionary<NPCCharacter, List<ObjectOnTime>>();

        private static void OffSchedule(NPCCharacter n)
        {
            if (_offSchedule.ContainsKey(n)) return;
            var took = new List<ObjectOnTime>();
            foreach (var ot in Object.FindObjectsOfType<ObjectOnTime>())
            {
                if (ot == null || ot.ObjectNPC == null || System.Array.IndexOf(ot.ObjectNPC, n) < 0) continue;
                var list = new List<NPCCharacter>(ot.ObjectNPC); list.Remove(n);
                ot.ObjectNPC = list.ToArray();
                took.Add(ot);
            }
            _offSchedule[n] = took;
        }

        private static void OnSchedule(NPCCharacter n)
        {
            if (!_offSchedule.TryGetValue(n, out var took)) return;
            _offSchedule.Remove(n);
            if (took.Count == 0) // hidden before the switch first looked (it only takes the ones on then): the ones that list its hours
                foreach (var ot in Object.FindObjectsOfType<ObjectOnTime>())
                    if (ot != null && ot.ObjectNPC != null && ot.TimeStay != null && System.Array.Exists(ot.TimeStay, t => t.NPCKey == n.NPCKey)) took.Add(ot);
            foreach (var ot in took)
            {
                if (ot == null || ot.ObjectNPC == null || System.Array.IndexOf(ot.ObjectNPC, n) >= 0) continue;
                var list = new List<NPCCharacter>(ot.ObjectNPC) { n };
                ot.ObjectNPC = list.ToArray();
            }
        }

        /// <summary>The map's own one (or ours) kept out of sight while someone has it: back once nobody has it.</summary>
        private static void BringBack()
        {
            for (int i = _keptOut.Count - 1; i >= 0; i--)
            {
                var n = _keptOut[i];
                if (n == null) { _keptOut.RemoveAt(i); _keptOutOurs.Remove(n); continue; }
                bool wasOurs = _keptOutOurs.Contains(n);
                if (wasOurs ? HolderOf(n.NPCKey) != Me : Hides(n.NPCKey, 0) && HolderOf(n.NPCKey) != Me) continue;
                _keptOut.RemoveAt(i); _keptOutOurs.Remove(n); _formerOurs.Remove(n);
                OnSchedule(n); // the game's shop hours decide again (off hours: it stays away)
                foreach (var k in new List<NPCCharacter>(_offSchedule.Keys)) if (k == null) _offSchedule.Remove(k);
                if (!n.gameObject.activeSelf) n.gameObject.SetActive(true);
                Plugin.Log.LogInfo($"{n.NPCKey} here is back: {(HolderOf(n.NPCKey) == Me ? "it is with us" : "nobody has it now")}.");
            }
        }

        private static void KeepOnlyHolders(string key, ulong holder)
        {
            var scene = SceneManager.GetActiveScene();
            if (_here == null) _here = Object.FindObjectsOfType<NPCCharacter>();
            foreach (var n in _here)
            {
                if (n == null || n.NPCKey != key || n.gameObject.scene != scene) continue;
                if (n.GetComponent<LiveTarget>() != null) continue; // someone's live one: their game takes it away
                ulong o = Marriage.OthersOwner(n);
                if (o == 0) { var t = n.GetComponent<OwnerTag>(); if (t != null) o = t.Owner; }
                if (o == 0 && (Ours(key) != null && !VillagerSync.IsCopy(n))) o = Me;
                if (o == 0 && _formerOurs.Contains(n)) o = Me;
                if (o == holder || !n.gameObject.activeSelf) continue;
                if (WaitForTheirs(key, holder)) continue;
                bool swap = _swapLogged.Remove(key) || (_movedAt.TryGetValue(key, out float mv) && Time.unscaledTime - mv <= 8f && PlayerSync.Instance?.AvatarRoot(holder) != null);
                // theirs stands where ours did: ours goes without the game's warp effect (no vanish to see)
                var warps = swap ? n.GetComponentsInChildren<NPCWarpSpawn>(true) : null;
                if (warps != null) foreach (var w in warps) w.OnDispose = false;
                bool copy = VillagerSync.IsCopy(n) || n.GetComponent<StayCopy>() != null;
                Plugin.Log.LogInfo($"{key} here ({(o == 0 ? "the map's own" : o == Me ? "ours" : Who(o) + "'s")}) {(copy ? "goes" : "kept out of sight")}: the one in the world is with {Who(holder)}.");
                if (copy) { VillagerSync.Instance?.Forget(n); Object.Destroy(n.gameObject); continue; }
                // the game's own one: out of sight, back when nobody has it (it walks home then);
                // off the game's shop-hours switch meanwhile, or it turns it on again every frame (a vanish puff each time)
                OffSchedule(n);
                VillagerSync.Instance?.Forget(n);
                n.gameObject.SetActive(false);
                if (warps != null) foreach (var w in warps) if (w != null) w.OnDispose = true;
                if (!_keptOut.Contains(n)) _keptOut.Add(n);
                if (o == Me) _keptOutOurs.Add(n);
            }
        }

        private static void RemoveOurs(string key, NPCFollower ours, string why)
        {
            var nm = Santhai.npcManger;
            nm.FollowerList.Remove(ours);
            Santhai.RefreshNPCList = true;
            try { Santhai.HUD?.NPCLists?.UpdateNPCList(); } catch { }
            Plugin.Log.LogInfo($"Our {key} ('{ours.SceneStay}') out of our list: {why}.");
            MarkFormerOurs(key);
            StaySync.SendNow();
        }

        private static void Unwed(string key, ulong newSpouse)
        {
            var pm = Santhai.playerManager; var rm = Santhai.relationshipManager;
            pm.RemoveEvented(WedEvent(key));
            if (rm != null) { rm.SetRelationShip(key, 6); rm.SetMaximumRelationship(); }
            Plugin.Log.LogInfo($"{key} married {Who(newSpouse)}: we are no longer married to it (relationship back to 6).");
            Marriage.NoteLeft(key);
            Tell(Lang.T($"{Who(newSpouse)} แต่งงานกับ{NameOf(key)}แล้ว - ถ้าอยากได้คืนต้องขอแต่งงานใหม่", $"{Who(newSpouse)} married {NameOf(key)}. Propose again to get them back"), 7f);
        }

        // ------------------------------------------------------------------ taking it

        /// <summary>Our wedding with it undone here (debug): the world doesn't have us as its spouse any more.</summary>
        internal static void OnUnwed(string key)
        {
            if (!On(key) || !_st.TryGetValue(key, out var st) || st.Spouse != Me) return;
            Set(key, st.Holder, 0, "we undid our wedding");
        }

        /// <summary>We just married it (the game marks us): it is ours now, whoever had it.</summary>
        internal static void OnWed(string key)
        {
            if (!On(key)) return;
            Set(key, Me, Me, "our wedding");
        }

        /// <summary>Calling the holder's one (shown here) to follow us: take it, if it may come.</summary>
        internal static void FollowCopy(NPCCharacter copy, ulong owner, bool warping)
        {
            string key = copy.NPCKey, name = NameOf(key);
            var st = _st[key];
            if (!_known) { if (!warping) Warn(Lang.T("รอข้อมูลจาก host สักครู่", "Waiting for the host's data")); return; }
            if (copy.GetComponent<LiveTarget>() != null) { if (!warping) Warn(Lang.T($"{name}กำลังติดตาม {Who(owner)} อยู่", $"{name} is following {Who(owner)}")); return; }
            if (st.Spouse != 0 && st.Spouse != Me) { if (!warping) Warn(Lang.T($"{name}แต่งงานกับ {Who(st.Spouse)} แล้ว - เรียกได้แค่คู่", $"{name} is married to {Who(st.Spouse)}. Only their spouse can call them")); return; }
            var nm = Santhai.npcManger;
            if (nm.GetFollowCount() >= nm.CanFollowingCount) { Warn(Lang.T("ผู้ติดตามเต็มแล้ว", "Your followers are full")); return; }
            if (Santhai.HUD != null) { Santhai.HUD.BackToFocusPlayer(); Santhai.HUD.CloseAll(); }
            TakeOver(copy, "Following", "", $"called it from {Who(owner)}");
        }

        /// <summary>
        /// The game adds another player's one to our list (our wedding, a quest's end): it becomes ours - one of our own
        /// stands where it stood, the shown one goes. False: not added (it can't come).
        /// </summary>
        internal static bool AddingCopy(NPCCharacter copy, ulong owner, bool live, string sceneStay, string sceneKey)
        {
            string key = copy.NPCKey;
            var st = _st[key];
            if (!Santhai.Wedding)
            {
                if (live) { Warn(Lang.T($"{NameOf(key)}กำลังติดตาม {Who(owner)} อยู่", $"{NameOf(key)} is following {Who(owner)}")); return false; }
                if (st.Spouse != 0 && st.Spouse != Me) { Warn(Lang.T($"{NameOf(key)}แต่งงานกับ {Who(st.Spouse)} แล้ว - เรียกได้แค่คู่", $"{NameOf(key)} is married to {Who(st.Spouse)}. Only their spouse can call them")); return false; }
            }
            TakeOver(copy, sceneStay, sceneKey, Santhai.Wedding ? $"our wedding (it was with {Who(owner)})" : $"the game gave it to us from {Who(owner)}");
            return false;
        }

        private static void TakeOver(NPCCharacter copy, string sceneStay, string sceneKey, string why)
        {
            string key = copy.NPCKey;
            var nm = Santhai.npcManger; var pm = Santhai.playerManager;
            var st = _st[key];
            Vector3 at = copy.transform.position;
            string baseUid = copy.UID ?? "";
            int cut = baseUid.IndexOf("@coop");
            if (cut >= 0) baseUid = baseUid.Substring(0, cut);
            Set(key, Me, Santhai.Wedding ? Me : st.Spouse, why);
            VillagerSync.Instance?.Forget(copy);
            Object.Destroy(copy.gameObject);
            StaySync.KeepSoon();
            var prefab = nm.FindNPCObjectResourceByKey(key);
            if (prefab == null) { Plugin.Log.LogWarning($"{key}: no prefab to stand here for ours."); return; }
            var own = Object.Instantiate(prefab, at, Quaternion.identity);
            own.Name = prefab.Name;
            var ours = Ours(key);
            if (ours != null) own.OnLoad(ours);
            else if (!string.IsNullOrEmpty(baseUid)) own.UID = baseUid;
            own.SceneStay = sceneStay; own.SceneUID = sceneKey;
            if (sceneStay == "Following")
            {
                var ai = own.GetComponent<AIController>();
                if (ai != null && pm != null && pm.Player != null) ai.SetLeader(pm.Player.gameObject);
            }
            nm.AddNPC(own, sceneStay, sceneKey);
            Santhai.RefreshNPCList = true;
            try { Santhai.HUD?.NPCLists?.UpdateNPCList(); } catch { }
            StaySync.SendNow();
            Plugin.Log.LogInfo($"{key} is ours now ({sceneStay}): ours stands where the shown one stood.");
        }
    }
}
