using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Multiplayer worlds, kept apart from single-player saves.
    /// - Host: a "multiplayer world" is one of the host's characters (the game stores a character and its world in
    ///   SaveGames/&lt;UID&gt;.es3). It is created from Multiplayer -> เริ่มเกม, hidden from the normal start page, and
    ///   has its own settings (max players, money mode).
    /// - Friends' characters in that world are bound to their Steam ID and stored on the HOST:
    ///   BepInEx/config/SanthaiCoop/worlds/&lt;worldUID&gt;/&lt;steamId&gt;.es3. When a friend joins, the host sends the file;
    ///   the friend's game installs it as a hidden character. While playing, the friend sends it back after every save.
    /// - A friend's copy can't be played alone (details only).
    /// </summary>
    internal static class MpWorlds
    {
        // ================================================================== registry

        [Serializable] internal class Member { public string SteamId; public string CharUid; public string Name; }
        [Serializable] internal class HostWorld { public string Uid; public int MaxPlayers = 4; public bool SharedMoney; public bool HouseNear = true; public int WaterHours; public bool SpouseCopies = true; public List<Member> Members = new List<Member>(); }
        [Serializable] internal class GuestChar { public string Uid; public string WorldUid; public string HostSteamId; public string HostName; }
        [Serializable] private class Registry { public List<HostWorld> Worlds = new List<HostWorld>(); public List<GuestChar> Chars = new List<GuestChar>(); }

        private static Registry _reg;
        private static string Dir => Path.Combine(BepInEx.Paths.ConfigPath, "SanthaiCoop");
        private static string RegistryFile => Path.Combine(Dir, "mp-worlds.txt");
        internal static string WorldDir(string worldUid) => Path.Combine(Dir, "worlds", worldUid);
        private static string SaveFile(string uid) => SaveTool.LootPath + "/SaveGames/" + uid + ".es3";

        private static Registry Reg
        {
            get
            {
                if (_reg != null) return _reg;
                try { _reg = File.Exists(RegistryFile) ? Parse(File.ReadAllLines(RegistryFile)) : null; }
                catch (Exception e) { Plugin.Log.LogError($"Could not read {RegistryFile}: {e.Message}"); }
                return _reg ??= new Registry();
            }
        }

        private static void SaveReg()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string tmp = RegistryFile + ".tmp";
                File.WriteAllLines(tmp, Format(Reg));
                if (File.Exists(RegistryFile)) File.Delete(RegistryFile);
                File.Move(tmp, RegistryFile);
            }
            catch (Exception e) { Plugin.Log.LogError($"Could not write {RegistryFile}: {e.Message}"); }
        }

        // One record per line, tab-separated:  W uid maxPlayers sharedMoney houseNear | M worldUid steamId charUid name | G uid worldUid hostSteamId hostName
        private const char Tab = (char)9;
        private static string Clean(string v) => (v ?? "").Replace(Tab, ' ').Replace((char)10, ' ').Replace((char)13, ' ');

        private static IEnumerable<string> Format(Registry r)
        {
            yield return "# Santhai Co-op multiplayer worlds (W = your world, M = a friend's character in it, G = your character in a friend's world)";
            foreach (var w in r.Worlds)
            {
                yield return string.Join(Tab.ToString(), "W", w.Uid, w.MaxPlayers.ToString(), w.SharedMoney ? "1" : "0", w.HouseNear ? "1" : "0", w.WaterHours.ToString(), w.SpouseCopies ? "1" : "0");
                foreach (var m in w.Members) yield return string.Join(Tab.ToString(), "M", w.Uid, m.SteamId, Clean(m.CharUid), Clean(m.Name));
            }
            foreach (var g in r.Chars) yield return string.Join(Tab.ToString(), "G", g.Uid, g.WorldUid, g.HostSteamId, Clean(g.HostName));
        }

        private static Registry Parse(string[] lines)
        {
            var r = new Registry();
            foreach (var line in lines)
            {
                var f = line.Split(Tab);
                if (f.Length < 2 || line.StartsWith("#")) continue;
                string Get(int i) => i < f.Length ? f[i] : "";
                switch (f[0])
                {
                    case "W":
                        r.Worlds.Add(new HostWorld { Uid = Get(1), MaxPlayers = int.TryParse(Get(2), out int mp) ? mp : 4, SharedMoney = Get(3) == "1", HouseNear = Get(4) != "0", WaterHours = int.TryParse(Get(5), out int wh) ? Mathf.Clamp(wh, 0, 24) : 0, SpouseCopies = Get(6) != "0" });
                        break;
                    case "M":
                        r.Worlds.FirstOrDefault(w => w.Uid == Get(1))?.Members.Add(new Member { SteamId = Get(2), CharUid = Get(3), Name = Get(4) });
                        break;
                    case "G":
                        r.Chars.Add(new GuestChar { Uid = Get(1), WorldUid = Get(2), HostSteamId = Get(3), HostName = Get(4) });
                        break;
                }
            }
            return r;
        }

        public static HostWorld WorldOf(string uid) => Reg.Worlds.FirstOrDefault(w => w.Uid == uid);
        public static GuestChar GuestOf(string uid) => Reg.Chars.FirstOrDefault(c => c.Uid == uid);
        public static bool IsMpCharacter(string uid) => WorldOf(uid) != null || GuestOf(uid) != null;

        // ================================================================== mode

        /// <summary>The start page was opened from Multiplayer -> เริ่มเกม (shows multiplayer worlds only).</summary>
        public static bool MpPage;
        private static bool _openingMp;

        private static CoopSession S => CoopSession.Instance;
        public static bool GuestInLobby => S != null && S.InLobby && !S.IsHost;
        /// <summary>Character lists show multiplayer characters only (and single-player ones are hidden).</summary>
        public static bool MpMode => MpPage || GuestInLobby;

        /// <summary>Host: the multiplayer world being played (also published in the lobby).</summary>
        public static string CurrentWorldUid { get; private set; } = "";
        public static HostWorld CurrentWorld => string.IsNullOrEmpty(CurrentWorldUid) ? null : WorldOf(CurrentWorldUid);

        /// <summary>Guest: what the host told us about our character in its world.</summary>
        private static string _offerWorld = "";
        private static bool _offerHas;
        private static string _offerUid = "";

        /// <summary>Guest: the host's current multiplayer world (from the lobby).</summary>
        public static string LobbyWorldUid => CoopFlow.Instance != null ? CoopFlow.Instance.HostWorldUid : "";

        /// <summary>Guest: our character for the host's current world, or null if we must create one.</summary>
        public static string GuestCharForLobby()
        {
            string world = LobbyWorldUid;
            if (string.IsNullOrEmpty(world)) return null;
            if (_offerWorld == world)
                return _offerHas && File.Exists(SaveFile(_offerUid)) ? _offerUid : null;
            var local = Reg.Chars.FirstOrDefault(c => c.WorldUid == world);
            return local != null && File.Exists(SaveFile(local.Uid)) ? local.Uid : null;
        }

        /// <summary>Multiplayer -> เริ่มเกม.</summary>
        public static void OpenMpStartPage()
        {
            var menu = UnityEngine.Object.FindObjectOfType<GUIMainmenu>();
            if (menu == null) return;
            _openingMp = true;
            try { menu.OpenPage("Start"); } finally { _openingMp = false; }
            MpPage = true;
            RefreshStartPage();
        }

        public static void RefreshStartPage()
        {
            var page = UnityEngine.Object.FindObjectOfType<GUICharacterStart>();
            if (page != null && page.isActiveAndEnabled) page.Reload();
        }

        // ================================================================== list filtering

        internal static List<CharacterSet> Filter(IEnumerable<CharacterSet> all)
        {
            var list = all.ToList();
            if (!MpMode) return list.Where(c => !IsMpCharacter(c.UID)).ToList();
            if (GuestInLobby)
            {
                string mine = GuestCharForLobby();
                return list.Where(c => c.UID == mine).ToList();
            }
            // Multiplayer page, not a guest: our worlds, plus characters we have in friends' worlds (details only).
            return list.Where(c => IsMpCharacter(c.UID)).ToList();
        }

        // ================================================================== create / start

        /// <summary>A character was just registered by the game's create page.</summary>
        internal static void OnCharacterCreated(string uid)
        {
            if (!MpMode || string.IsNullOrEmpty(uid)) return;
            if (GuestInLobby)
            {
                string world = LobbyWorldUid;
                if (string.IsNullOrEmpty(world)) return;
                Reg.Chars.RemoveAll(c => c.WorldUid == world);
                Reg.Chars.Add(new GuestChar { Uid = uid, WorldUid = world, HostSteamId = S.HostId.m_SteamID.ToString(), HostName = S.NameOf(S.HostId) });
                _offerWorld = world; _offerHas = true; _offerUid = uid;
                S.Log($"Created your character for {S.NameOf(S.HostId)}'s world.");
            }
            else
            {
                Reg.Worlds.Add(new HostWorld { Uid = uid, MaxPlayers = S != null ? S.MaxPlayers : 4, SharedMoney = Plugin.SharedMoneyDefault.Value, HouseNear = Plugin.HouseNearDefault.Value, WaterHours = Mathf.Clamp(Plugin.WaterHoursDefault.Value, 0, 24), SpouseCopies = Plugin.SpouseCopiesDefault.Value });
                S?.Log($"Created a new multiplayer world ({(Plugin.HouseNearDefault.Value ? "houses side by side" : "a yard each")}, {(Plugin.SpouseCopiesDefault.Value ? "a Chef J / Chin each" : "one Chef J / Chin in the world")}, up to {(S != null ? S.MaxPlayers : 4)} players).");
            }
            SaveReg();
            EnsureOwnFile(uid);
        }

        /// <summary>
        /// The game keeps a new character's keys in lsg.es3 until the next launch splits them into SaveGames/UID.es3.
        /// Do that split now (same way the game does), so the character's file exists and all later saves go there.
        /// </summary>
        internal static void EnsureOwnFile(string uid)
        {
            string file = SaveFile(uid);
            if (File.Exists(file)) return;
            try
            {
                var settings = new ES3Settings { postprocessRawCachedData = false };
                if (!ES3.FileExists(SaveTool.SaveGamePath, settings)) return;
                int n = 0;
                foreach (string key in ES3.GetKeys(SaveTool.SaveGamePath, settings))
                {
                    if (!key.Contains(uid)) continue;
                    object value = ES3.Load(key, SaveTool.SaveGamePath);
                    if (value == null) continue;
                    ES3.Save(key, value, file);
                    n++;
                }
                SaveTool.CharacterText = ""; // let SaveTool.GetOwner re-read CHAR
                Plugin.Log.LogInfo($"Split {n} keys of {uid} into its own save file.");
            }
            catch (Exception e) { Plugin.Log.LogError($"Could not create the save file for {uid}: {e}"); }
        }

        /// <summary>The start button. Returns false (with a message) to block it.</summary>
        internal static bool BeforeStart(string uid, out string whyNot)
        {
            whyNot = null;
            var s = S;
            var guest = GuestOf(uid);
            if (GuestInLobby)
            {
                if (uid != GuestCharForLobby()) { whyNot = Lang.T("เลือกตัวละครของโลกนี้ (หรือสร้างใหม่ถ้ายังไม่มี)", "Pick this world's character (or create one if you don't have one)"); return false; }
                return true;
            }
            if (guest != null)
            {
                whyNot = Lang.T($"ตัวละครนี้อยู่ในโลกของ {guest.HostName} - เล่นได้เมื่อ join โลกนั้นเท่านั้น", $"This character belongs to {guest.HostName}'s world. You can only play it by joining that world");
                return false;
            }
            var world = WorldOf(uid);
            if (world != null)
            {
                CurrentWorldUid = uid;
                if (s != null && s.SteamReady)
                {
                    s.SetMaxPlayers(world.MaxPlayers);
                    if (!s.InLobby && !s.Busy) s.Host();
                    else if (s.IsHost) SendOffersToAll();
                }
                return true;
            }
            // A single-player character: the online world closes.
            CurrentWorldUid = "";
            if (s != null && s.InLobby && s.IsHost)
            {
                s.Leave("single player", byUser: true);
                CoopChat.Instance?.System(Lang.T("ปิดโลกออนไลน์ - ตัวละครนี้เป็นโลก single player", "Online world closed. This character is single player"));
            }
            return true;
        }

        public static void SetCurrentWorldMaxPlayers(int value)
        {
            var w = CurrentWorld;
            if (w == null) return;
            w.MaxPlayers = value;
            SaveReg();
        }

        // ================================================================== network: character files

        private const int Chunk = 60000;

        private class Incoming { public byte[] Data; public int Received; public string World, CharUid, Name; public bool Has; }
        private static readonly Dictionary<ulong, Incoming> _incoming = new Dictionary<ulong, Incoming>();

        private static void SendFile(MsgType type, CSteamID to, string world, string charUid, string name, bool has, byte[] bytes)
        {
            bytes ??= Array.Empty<byte>();
            int offset = 0;
            do
            {
                int len = Math.Min(Chunk, bytes.Length - offset);
                using var ms = new MemoryStream(len + 256);
                using var w = new BinaryWriter(ms, Encoding.UTF8);
                w.Write((byte)type);
                w.Write(world); w.Write(charUid ?? ""); w.Write(name ?? ""); w.Write(has);
                w.Write(bytes.Length); w.Write(offset); w.Write(len);
                w.Write(bytes, offset, len);
                w.Flush();
                byte[] msg = ms.ToArray();
                SteamTransport.Send(to, msg, msg.Length, reliable: true);
                offset += len;
            } while (offset < bytes.Length);
        }

        /// <summary>Returns the full file once its last chunk arrives.</summary>
        private static Incoming ReadChunk(ulong from, byte[] data)
        {
            using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
            string world = r.ReadString(), charUid = r.ReadString(), name = r.ReadString();
            bool has = r.ReadBoolean();
            int total = r.ReadInt32(), offset = r.ReadInt32(), len = r.ReadInt32();
            byte[] part = r.ReadBytes(len);
            if (offset == 0 || !_incoming.TryGetValue(from, out var inc) || inc.Data.Length != total)
                _incoming[from] = inc = new Incoming { Data = new byte[total], World = world, CharUid = charUid, Name = name, Has = has };
            Buffer.BlockCopy(part, 0, inc.Data, offset, len);
            inc.Received += len;
            if (inc.Received < total) return null;
            _incoming.Remove(from);
            return inc;
        }

        // ---- host -> guest: "your character in this world" (or "you have none yet")

        internal static void OnPeerReady(CSteamID peer)
        {
            if (S == null || !S.IsHost || CurrentWorld == null) return;
            SendOffer(peer);
        }

        private static void SendOffersToAll()
        {
            foreach (var p in S.Peers.Values) if (p.HelloReceived && p.Protocol == Plugin.ProtocolVersion) SendOffer(p.Id);
        }

        private static void SendOffer(CSteamID peer)
        {
            var world = CurrentWorld;
            if (world == null) return;
            var m = world.Members.FirstOrDefault(x => x.SteamId == peer.m_SteamID.ToString());
            string file = m != null ? Path.Combine(WorldDir(world.Uid), m.SteamId + ".es3") : null;
            if (m == null || !File.Exists(file))
            {
                SendFile(MsgType.CharOffer, peer, world.Uid, "", "", false, null);
                return;
            }
            SendFile(MsgType.CharOffer, peer, world.Uid, m.CharUid, m.Name, true, File.ReadAllBytes(file));
            Plugin.Log.LogInfo($"Sent {m.Name} ({S.NameOf(peer)}) their character for this world.");
        }

        internal static void OnCharOffer(ulong from, byte[] data)
        {
            var inc = ReadChunk(from, data);
            if (inc == null) return;
            _offerWorld = inc.World; _offerHas = inc.Has; _offerUid = inc.CharUid;
            if (!inc.Has) { S?.Log("No character of yours in this world yet: create one."); RefreshStartPage(); return; }

            // Never overwrite the character we are playing right now.
            if (CoopFlow.LocalInWorld && Santhai.playerManager != null && Santhai.playerManager.PlayerUID == inc.CharUid) return;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string file = SaveFile(inc.CharUid);
                File.WriteAllBytes(file + ".tmp", inc.Data);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                Reg.Chars.RemoveAll(c => c.WorldUid == inc.World || c.Uid == inc.CharUid);
                Reg.Chars.Add(new GuestChar { Uid = inc.CharUid, WorldUid = inc.World, HostSteamId = from.ToString(), HostName = S.NameOf(new CSteamID(from)) });
                SaveReg();
                long tWrite = sw.ElapsedMilliseconds;
                SaveTool.ReloadCharacters();
                SaveTool.CharacterText = "";
                long tReload = sw.ElapsedMilliseconds;
                S?.Log($"Got your character '{inc.Name}' from the host.");
                RefreshStartPage();
                if (sw.ElapsedMilliseconds > 100)
                    Plugin.Log.LogInfo($"Installing our character took {sw.ElapsedMilliseconds} ms ({inc.Data.Length / 1024} KB): writing {tWrite} ms, the game re-reading its characters {tReload - tWrite} ms, the start page {sw.ElapsedMilliseconds - tReload} ms.");
            }
            catch (Exception e) { Plugin.Log.LogError($"Could not install the character from the host: {e}"); }
        }

        // ---- guest -> host: our character after each save

        private static float _uploadAt = -1f, _nextPeriodic;

        /// <summary>Guest playing its multiplayer character in the host's world.</summary>
        private static string PlayingGuestChar()
        {
            if (!GuestInLobby || !CoopFlow.InSharedWorld || Santhai.playerManager == null) return null;
            string uid = Santhai.playerManager.PlayerUID;
            return GuestOf(uid) != null ? uid : null;
        }

        private static bool _savingForHost;
        private static float _lastSaveBroadcast;

        internal static void OnGameSaved()
        {
            string guest = PlayingGuestChar();
            if (guest != null)
            {
                SaveExactSpot(guest);
                _uploadAt = Time.unscaledTime + 1.5f;
            }
            WorldObjectSync.OnHostSaved(); // our world's destroyed objects (everyone's) go with our save
            ChestSync.Save();
            GroundItemSync.Save();
            // Host saved (e.g. walked into a house): everyone saves too, each with their own save screen.
            var s = S;
            if (s != null && s.IsHost && s.InLobby && CoopFlow.InSharedWorld && Time.unscaledTime - _lastSaveBroadcast > 5f)
            {
                _lastSaveBroadcast = Time.unscaledTime;
                s.Broadcast(new[] { (byte)MsgType.SaveNow }, reliable: true);
            }
        }

        /// <summary>Key (inside the character's own save file) holding where it stood when last saved: map|x|y.</summary>
        internal static string SpotKey(string uid) => uid + "_COOP_SPOT";

        /// <summary>The game only remembers the map and the last door used; keep the exact spot too.</summary>
        private static void SaveExactSpot(string uid)
        {
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null || Santhai.IsLoadingScene) return;
            var p = pm.Player.transform.position;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            SaveTool.SetString(SpotKey(uid), UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "|" +
                p.x.ToString(ci) + "|" + p.y.ToString(ci));
        }

        /// <summary>Where this character stood when last saved, if it was in <paramref name="scene"/>.</summary>
        internal static bool TryGetExactSpot(string uid, string scene, out Vector2 pos)
        {
            pos = default;
            var f = SaveTool.GetString(SpotKey(uid), "").Split('|');
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            return f.Length == 3 && f[0] == scene &&
                   float.TryParse(f[1], System.Globalization.NumberStyles.Float, ci, out pos.x) &&
                   float.TryParse(f[2], System.Globalization.NumberStyles.Float, ci, out pos.y);
        }

        /// <summary>Guest: the host saved; save our character now (it is then sent to the host).</summary>
        private static bool _hostSavePending;

        internal static void OnHostSaved()
        {
            if (_savingForHost || PlayingGuestChar() == null) return;
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null) return;
            // Not while a map loads, something covers the screen or a save of ours runs: the game's save would wait
            // behind that cover for good (stuck on "saving"). Done as soon as the screen is free.
            if (Santhai.IsLoadingScene || !Santhai.IsPlayable || !pm.IsSavedGame) { _hostSavePending = true; return; }
            _hostSavePending = false;
            _savingForHost = true;
            try { pm.SaveGame(); }
            catch (Exception e) { Plugin.Log.LogWarning($"Save with host failed: {e.Message}"); }
            finally { _savingForHost = false; }
        }

        internal static void Tick()
        {
            if (PlayingGuestChar() == null) return;
            if (_hostSavePending && !Santhai.IsLoadingScene && Santhai.IsPlayable) OnHostSaved();
            if (_uploadAt > 0f && Time.unscaledTime >= _uploadAt) { _uploadAt = -1f; UploadNow(); }
            else if (Time.unscaledTime >= _nextPeriodic) { _nextPeriodic = Time.unscaledTime + 60f; UploadNow(); }
        }

        /// <summary>Send our character file (as last saved) to the host.</summary>
        internal static void UploadNow()
        {
            string uid = PlayingGuestChar();
            if (uid == null) return;
            var g = GuestOf(uid);
            string file = SaveFile(uid);
            if (!File.Exists(file)) EnsureOwnFile(uid);
            if (!File.Exists(file)) return;
            try
            {
                byte[] bytes;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    bytes = new byte[fs.Length];
                    int read = 0;
                    while (read < bytes.Length) read += fs.Read(bytes, read, bytes.Length - read);
                }
                string name = SaveTool.GetString(uid + "_NAME", uid);
                SendFile(MsgType.CharUpload, S.HostId, g.WorldUid, uid, name, true, bytes);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Character upload failed: {e.Message}"); }
        }

        internal static void OnCharUpload(ulong from, byte[] data)
        {
            var inc = ReadChunk(from, data);
            if (inc == null || inc.Data.Length == 0) return;
            var world = WorldOf(inc.World);
            if (world == null) { Plugin.Log.LogWarning($"Upload for unknown world {inc.World} ignored."); return; }
            try
            {
                string dir = WorldDir(world.Uid);
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, from + ".es3");
                File.WriteAllBytes(file + ".tmp", inc.Data);
                if (File.Exists(file)) File.Copy(file, file + ".bak", true);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                var m = world.Members.FirstOrDefault(x => x.SteamId == from.ToString());
                if (m == null) world.Members.Add(m = new Member { SteamId = from.ToString() });
                bool first = string.IsNullOrEmpty(m.CharUid);
                m.CharUid = inc.CharUid;
                m.Name = inc.Name;
                SaveReg();
                if (first) S?.Log($"{S.NameOf(new CSteamID(from))}'s character '{inc.Name}' is now saved in this world.");
            }
            catch (Exception e) { Plugin.Log.LogError($"Could not store a friend's character: {e}"); }
        }

        // ================================================================== patches

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix, HarmonyPatch(typeof(CharacterManager), nameof(CharacterManager.GetPlayers))]
            private static void AfterGetPlayers(ref CharacterSet[] __result)
            {
                if (__result == null) return;
                try { __result = Filter(__result).ToArray(); } catch (Exception e) { Plugin.Log.LogWarning($"List filter: {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(CharacterManager), nameof(CharacterManager.GetPlayersAsync))]
            private static void BeforeGetPlayersAsync(ref Action<List<CharacterSet>> callback)
            {
                var original = callback;
                if (original == null) return;
                callback = list =>
                {
                    List<CharacterSet> filtered = list;
                    try { filtered = Filter(list); } catch (Exception e) { Plugin.Log.LogWarning($"List filter: {e.Message}"); }
                    original(filtered);
                };
            }

            [HarmonyPostfix, HarmonyPatch(typeof(CharacterManager), nameof(CharacterManager.RegisterPlayer))]
            private static void AfterRegister(string uid, bool __result)
            {
                if (!__result) return;
                try { OnCharacterCreated(uid); } catch (Exception e) { Plugin.Log.LogError($"MP create: {e}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(GUIMainmenu), nameof(GUIMainmenu.OpenPage))]
            private static void BeforeOpenPage(GUIMainmenu __instance, string page)
            {
                // Only the main menu's own "เริ่มเกม" means single player; create-page -> start page keeps the mode.
                if (page == "Start" && !_openingMp && __instance.OpenningPage == "Welcome") MpPage = false;
                if (page == "Welcome") MpPage = false;
            }

            /// <summary>Hide "create" when a friend already has a character here; hide "play" on details-only characters.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(GUICharacterStart), nameof(GUICharacterStart.Update))]
            private static void AfterStartPageUpdate(GUICharacterStart __instance)
            {
                try
                {
                    var list = __instance.CharacterList;
                    int i = __instance.indexPreview;
                    bool hasSelection = list != null && i >= 0 && i < list.Length;
                    if (GuestInLobby)
                    {
                        // Friend: only the centre "สร้างตัวละคร" (when it has no character here), never the corner "สร้าง +".
                        bool canCreate = !string.IsNullOrEmpty(LobbyWorldUid) && GuestCharForLobby() == null;
                        Hide(__instance.BTcreate);
                        if (!canCreate) Hide(__instance.BTcreate2);
                        else if (__instance.BTcreate2 != null && !__instance.BTcreate2.activeSelf && (list == null || list.Length == 0))
                            __instance.BTcreate2.SetActive(true);
                        Hide(__instance.BTremove);
                        // No start button until the host is in its world.
                        if (!CoopFlow.CanStartCharacter(out _)) Hide(__instance.BTplay);
                    }
                    else if (hasSelection && GuestOf(list[i].UID) != null)
                    {
                        Hide(__instance.BTplay); // a character in a friend's world: details only
                    }
                    // Our multiplayer worlds: the name stays as the game shows it; the world's settings get their own box.
                    var nameText = __instance.CharacterName;
                    if (nameText != null)
                    {
                        string txt = nameText.text ?? "";
                        int cut = txt.IndexOf('\n');
                        if (cut >= 0) nameText.text = txt.Substring(0, cut); // left over from an older version
                    }
                    var world = hasSelection && !GuestInLobby ? WorldOf(list[i].UID) : null;
                    ShowWorldBox(__instance, world);
                }
                catch (Exception e) { if (_boxErrors++ < 3) Plugin.Log.LogWarning($"World info box: {e.Message}"); }
            }

            private static int _boxErrors;

            // ---- "world settings" box to the right of the character's info panel

            private static GameObject _worldBox;
            private static UnityEngine.UI.Text _worldText;
            private static GUICharacterStart _worldBoxFor;
            private static string _worldBoxText;

            private static void ShowWorldBox(GUICharacterStart page, HostWorld world)
            {
                var nameText = page.CharacterName;
                if (nameText == null) return;
                // The info panel the name sits in (CharacterInfoTab in the game).
                var tab = nameText.rectTransform.parent as RectTransform;
                if (tab == null) return;
                if (_worldBoxFor != page || _worldBox == null)
                {
                    if (_worldBox != null) UnityEngine.Object.Destroy(_worldBox);
                    _worldBoxFor = page;
                    _worldBoxText = null;
                    _worldBox = new GameObject("SanthaiCoop.WorldInfo", typeof(RectTransform), typeof(UnityEngine.UI.Image));
                    var rt = (RectTransform)_worldBox.transform;
                    rt.SetParent(tab.parent, false);
                    rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                    rt.pivot = new Vector2(0f, 0.5f); // grows right from its left edge, centred on the character
                    var bg = _worldBox.GetComponent<UnityEngine.UI.Image>();
                    var tabImg = tab.GetComponent<UnityEngine.UI.Image>();
                    if (tabImg != null) { bg.sprite = tabImg.sprite; bg.type = tabImg.type; bg.color = tabImg.color; bg.pixelsPerUnitMultiplier = tabImg.pixelsPerUnitMultiplier; }
                    else bg.color = new Color(0f, 0f, 0f, 0.6f);
                    bg.raycastTarget = false;
                    var textGo = new GameObject("Text", typeof(RectTransform), typeof(UnityEngine.UI.Text));
                    var trt = (RectTransform)textGo.transform;
                    trt.SetParent(rt, false);
                    trt.anchorMin = Vector2.zero; trt.anchorMax = Vector2.one;
                    trt.offsetMin = new Vector2(18f, 10f); trt.offsetMax = new Vector2(-18f, -10f);
                    _worldText = textGo.GetComponent<UnityEngine.UI.Text>();
                    _worldText.font = nameText.font;
                    _worldText.fontSize = Mathf.Max(12, Mathf.RoundToInt(nameText.fontSize * 0.85f));
                    _worldText.color = nameText.color;
                    _worldText.alignment = TextAnchor.UpperLeft;
                    _worldText.supportRichText = true;
                    _worldText.lineSpacing = 1.2f; // room for Thai marks
                    _worldText.horizontalOverflow = HorizontalWrapMode.Overflow;
                    _worldText.verticalOverflow = VerticalWrapMode.Overflow;
                    _worldText.raycastTarget = false;
                    Plugin.Log.LogInfo($"World info box added next to {tab.name}.");
                }
                bool show = world != null && tab.gameObject.activeInHierarchy;
                if (_worldBox.activeSelf != show) _worldBox.SetActive(show);
                if (!show) return;

                // To the right of the character model (it stands in the world: find it on screen).
                var box = (RectTransform)_worldBox.transform;
                var parent = (RectTransform)box.parent;
                if (!PlaceRightOfModel(page, parent, box)) { _worldBox.SetActive(false); return; }

                string names = "";
                foreach (var m in world.Members) if (!string.IsNullOrEmpty(m.Name)) names += (names.Length > 0 ? ", " : "") + m.Name;
                string text = Lang.T("เงิน: ", "Money: ") + (world.SharedMoney ? Lang.T("ใช้ร่วมกัน", "shared") : Lang.T("แยกกัน", "separate")) + "\n" +
                              Lang.T("บ้าน: ", "Houses: ") + (world.HouseNear ? Lang.T("ใกล้กัน", "side by side") : Lang.T("ไกลกัน", "apart")) + "\n" +
                              Lang.T("ดินชื้นนานสุด: ", "Crops stay wet: ") + CropWater.HoursText(world.WaterHours) + "\n" +
                              Lang.T("คู่แต่งงาน: ", "Spouses: ") + (world.SpouseCopies ? Lang.T("ซ้ำกันได้ (คนละตัว)", "one each per player") : Lang.T("ตัวเดียวทั้งโลก", "one for the whole world")) + "\n" +
                              Lang.T($"จำนวนคน: {world.MaxPlayers}", $"Players: {world.MaxPlayers}") +
                              (names.Length > 0 ? Lang.T("\nเพื่อนในโลกนี้: ", "\nFriends in this world: ") + names : "");
                if (text == _worldBoxText) return;
                _worldBoxText = text;
                _worldText.text = text;
                box.sizeDelta = new Vector2(_worldText.preferredWidth + 36f, _worldText.preferredHeight + 20f);
            }

            /// <summary>Puts the box's left edge just right of the character model, level with its middle.</summary>
            private static bool PlaceRightOfModel(GUICharacterStart page, RectTransform parent, RectTransform box)
            {
                var model = page.Previewer != null ? page.Previewer.gameObject : null;
                var cam = Camera.main;
                if (model == null || cam == null) return false;
                bool any = false;
                var b = new Bounds();
                foreach (var sr in model.GetComponentsInChildren<SpriteRenderer>())
                {
                    if (!sr.enabled || !sr.gameObject.activeInHierarchy || sr.sprite == null) continue;
                    if (!any) { b = sr.bounds; any = true; } else b.Encapsulate(sr.bounds);
                }
                if (!any) return false;
                var screen = cam.WorldToScreenPoint(new Vector3(b.max.x, b.center.y, b.center.z));
                var canvas = parent.GetComponentInParent<Canvas>();
                var uiCam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, screen, uiCam, out var local)) return false;
                var r = parent.rect;
                box.anchoredPosition = new Vector2(local.x + 30f - r.center.x, local.y - r.center.y);
                return true;
            }

            private static void Hide(GameObject go) { if (go != null && go.activeSelf) go.SetActive(false); }

            private static readonly List<GameObject> _modeControls = new List<GameObject>();
            private static GUICharacterCreator _modeFor;

            // ---- host creating a multiplayer world: "เงินใช้ร่วมกัน" checkbox above "โหมดเอาจริง" (fixed per world)

            // ---- host creating a multiplayer world: our option rows above "โหมดเอาจริง" (fixed per world)

            private class OptionRow
            {
                public GameObject Row, Check, Label;
                public Component Text;
                public System.Func<bool> Ticked;
                public System.Func<string> Caption;
            }

            private static readonly List<OptionRow> _rows = new List<OptionRow>();
            private static GUICharacterCreator _moneyFor;

            private static string Th(string th, string en) => Santhai.Language == Santhai.GameLanguage.TH ? th : en;

            private static void EnsureMoneyRow(GUICharacterCreator c)
            {
                if (_moneyFor == c && _rows.Count > 0) return;
                _moneyFor = c;
                foreach (var r in _rows)
                {
                    if (r.Check != null && (r.Row == null || !r.Check.transform.IsChildOf(r.Row.transform))) UnityEngine.Object.Destroy(r.Check);
                    if (r.Row != null) UnityEngine.Object.Destroy(r.Row);
                    if (r.Label != null) UnityEngine.Object.Destroy(r.Label);
                }
                _rows.Clear();

                UnityEngine.UI.Button mode = null;
                foreach (var b in c.GetComponentsInChildren<UnityEngine.UI.Button>(true))
                {
                    var ev = b.onClick;
                    for (int k = 0; k < ev.GetPersistentEventCount(); k++)
                        if (ev.GetPersistentMethodName(k) == "SelectedGameMode") { mode = b; break; }
                    if (mode != null) break;
                }
                if (mode == null) { Plugin.Log.LogWarning("Create page: no game-mode checkbox found; world options not added."); return; }

                var src = (RectTransform)mode.transform;
                const float step = 98f; // one row, like "โหมดเอาจริง" -> "ยอดมนุษย์"
                Vector2 slot = src.anchoredPosition;
                var tickSrc = c.EnabledImg != null ? c.EnabledImg.transform as RectTransform : null;
                Vector2 tickSlot = tickSrc != null ? tickSrc.anchoredPosition : Vector2.zero;
                var labelSrc = NearestLabel(c, src);
                Vector2 labelSlot = labelSrc != null ? ((RectTransform)labelSrc.transform).anchoredPosition : Vector2.zero;

                var defs = new List<(System.Func<string> caption, System.Func<bool> ticked, System.Action click, bool hasTick)>
                {
                    (() => Th("เงินใช้ร่วมกัน", "Shared money"), () => Plugin.SharedMoneyDefault.Value,
                        () => Plugin.SharedMoneyDefault.Value = !Plugin.SharedMoneyDefault.Value, true),
                    (() => Th("บ้านใกล้กัน", "Houses side by side"), () => Plugin.HouseNearDefault.Value,
                        () => Plugin.HouseNearDefault.Value = !Plugin.HouseNearDefault.Value, true),
                    (() => Th("คู่แต่งงานซ้ำกันได้", "Spouses: one each per player"), () => Plugin.SpouseCopiesDefault.Value,
                        () => Plugin.SpouseCopiesDefault.Value = !Plugin.SpouseCopiesDefault.Value, true),
                    (() => Th($"ดินชื้นนานสุด: {CropWater.HoursText(Plugin.WaterHoursDefault.Value)} (กดเพื่อเปลี่ยน)", $"Crops stay wet: {CropWater.HoursText(Plugin.WaterHoursDefault.Value)} (click to change)"), () => false,
                        () => Plugin.WaterHoursDefault.Value = CropWater.NextHours(Plugin.WaterHoursDefault.Value), false),
                    (() => Th($"จำนวนคน: {CoopSession.Instance?.MaxPlayers ?? Plugin.MaxPlayersCap} (กดเพื่อเปลี่ยน)", $"Players: {CoopSession.Instance?.MaxPlayers ?? Plugin.MaxPlayersCap} (click to change)"), () => false,
                        () =>
                        {
                            var s = CoopSession.Instance;
                            if (s == null) return;
                            int n = s.MaxPlayers + 1;
                            if (n > Plugin.MaxPlayersCap) n = Plugin.MinPlayers;
                            s.SetMaxPlayers(n);
                        }, false),
                };
                // Our rows take the top slots; the game's mode rows below move down (there's no room above).
                ShiftColumnDown(c, src, step * defs.Count);

                for (int i = 0; i < defs.Count; i++)
                {
                    var d = defs[i];
                    var off = new Vector2(0f, -step * i);
                    var row = new OptionRow { Ticked = d.ticked, Caption = d.caption };
                    row.Row = UnityEngine.Object.Instantiate(mode.gameObject, src.parent, false);
                    row.Row.name = "SanthaiCoop.WorldOption" + i;
                    ((RectTransform)row.Row.transform).anchoredPosition = slot + off;
                    var btn = row.Row.GetComponent<UnityEngine.UI.Button>();
                    btn.onClick = new UnityEngine.UI.Button.ButtonClickedEvent();
                    var click = d.click;
                    btn.onClick.AddListener(() => { click(); Santhai.PlayButtonSound(muliply: false, "WorldOption"); });

                    var tick = c.EnabledImg != null ? c.EnabledImg.transform : null;
                    if (tick != null && tick.IsChildOf(src)) row.Check = row.Row.transform.Find(PlayerSync.PathOf(tick, src))?.gameObject;
                    else if (tick != null)
                    {
                        row.Check = UnityEngine.Object.Instantiate(tick.gameObject, tick.parent, false);
                        ((RectTransform)row.Check.transform).anchoredPosition = tickSlot + off;
                    }
                    if (!d.hasTick && row.Check != null) { row.Check.SetActive(false); row.Check = null; }

                    Component label = null;
                    foreach (var t in row.Row.GetComponentsInChildren<UnityEngine.UI.Text>(true)) { label = t; break; }
                    if (label == null)
                        foreach (var t in row.Row.GetComponentsInChildren<TMPro.TMP_Text>(true)) { label = t; break; }
                    if (label == null && labelSrc != null)
                    {
                        row.Label = UnityEngine.Object.Instantiate(labelSrc.gameObject, labelSrc.transform.parent, false);
                        ((RectTransform)row.Label.transform).anchoredPosition = labelSlot + off;
                        label = (Component)row.Label.GetComponent<UnityEngine.UI.Text>() ?? row.Label.GetComponent<TMPro.TMP_Text>();
                    }
                    if (label != null)
                        foreach (var mb in label.GetComponents<MonoBehaviour>())
                            if (mb != null && mb.GetType().Name == "TextFromLanguage") UnityEngine.Object.DestroyImmediate(mb);
                    row.Text = label;
                    _rows.Add(row);
                }
                Plugin.Log.LogInfo($"Create page: {_rows.Count} world options added (money, houses, spouses, crops, players).");
            }

            private static void SetRowText(OptionRow r)
            {
                string text = r.Caption();
                if (r.Text is UnityEngine.UI.Text ut) { if (ut.text != text) ut.text = text; }
                else if (r.Text is TMPro.TMP_Text tt) { if (tt.text != text) tt.text = text; }
            }

            /// <summary>The checkbox's label when it isn't inside it: a visible text to its right, on the same line.</summary>
            private static Component NearestLabel(GUICharacterCreator c, RectTransform box)
            {
                if (box.GetComponentInChildren<UnityEngine.UI.Text>(true) != null || box.GetComponentInChildren<TMPro.TMP_Text>(true) != null) return null;
                float row = Mathf.Abs(box.TransformVector(new Vector3(0f, 98f, 0f)).y);
                Component best = null; float bestD = float.MaxValue;
                void Consider(Component t, string text)
                {
                    if (!t.gameObject.activeInHierarchy || string.IsNullOrEmpty(text) || text.Length < 3) return;
                    var d = t.transform.position - box.position;
                    if (d.x <= 0f || Mathf.Abs(d.y) > row * 0.4f) return;
                    if (d.x < bestD) { bestD = d.x; best = t; }
                }
                foreach (var t in c.GetComponentsInChildren<UnityEngine.UI.Text>(true)) Consider(t, t.text);
                foreach (var t in c.GetComponentsInChildren<TMPro.TMP_Text>(true)) Consider(t, t.text);
                return best;
            }

            /// <summary>
            /// Moves the left column from the mode checkbox down (its label, tick, the "ยอดมนุษย์" row) by one row,
            /// once per page. Only things at the box's height or lower and roughly in its column are moved.
            /// </summary>
            private static readonly List<RectTransform> _column = new List<RectTransform>();
            private static readonly List<Vector2> _columnHome = new List<Vector2>();
            private static float _columnStep;
            private static bool _columnDown, _hooked;

            /// <summary>Column down while our option shows (multiplayer world), back to normal otherwise.</summary>
            private static void SetColumnDown(bool down)
            {
                if (!_hooked) { Canvas.willRenderCanvases += EnforceColumn; _hooked = true; }
                if (down == _columnDown) return;
                _columnDown = down;
                EnforceColumn();
            }

            /// <summary>
            /// The page puts its mode rows back every frame (animation), so the positions are applied again right
            /// before the UI is drawn.
            /// </summary>
            private static void EnforceColumn()
            {
                for (int i = 0; i < _column.Count; i++)
                {
                    var rt = _column[i];
                    if (rt == null) continue;
                    var want = _columnDown ? _columnHome[i] - new Vector2(0f, _columnStep) : _columnHome[i];
                    if (rt.anchoredPosition != want) rt.anchoredPosition = want;
                }
            }

            /// <summary>
            /// Moves the game's mode rows down one row: the "โหมดเอาจริง" checkbox, its label and tick, and the
            /// "ยอดมนุษย์" row. Only these known pieces (a broad search also caught the stats panel).
            /// </summary>
            private static void ShiftColumnDown(GUICharacterCreator c, RectTransform box, float step)
            {
                SetColumnDown(false);
                _column.Clear();
                _columnHome.Clear();
                _columnStep = step;
                void Add(Transform t)
                {
                    if (t is RectTransform rt && !_column.Contains(rt))
                    {
                        // skip anything already inside a piece we move
                        foreach (var other in _column) if (rt.IsChildOf(other)) return;
                        _column.Add(rt);
                        _columnHome.Add(rt.anchoredPosition);
                    }
                }
                Add(box);
                var label = NearestLabel(c, box);
                if (label != null) Add(label.transform);
                if (c.EnabledImg != null && !c.EnabledImg.transform.IsChildOf(box)) Add(c.EnabledImg.transform);
                if (c.AdvancedSelector != null) Add(c.AdvancedSelector.transform);
                if (c.AdvancedIcon != null) Add(c.AdvancedIcon.transform);
                SetColumnDown(true);

            }

            [HarmonyPostfix, HarmonyPatch(typeof(GUICharacterCreator), "Update")]
            private static void AfterCreatorMoney(GUICharacterCreator __instance)
            {
                try
                {
                    bool show = MpPage && !GuestInLobby;
                    if (show) EnsureMoneyRow(__instance);
                    if (_moneyFor == __instance) SetColumnDown(show);
                    foreach (var r in _rows)
                    {
                        if (r.Row != null && r.Row.activeSelf != show) r.Row.SetActive(show);
                        if (r.Label != null && r.Label.activeSelf != show) r.Label.SetActive(show);
                        if (r.Check != null)
                        {
                            bool on = show && r.Ticked();
                            if (r.Check.activeSelf != on) r.Check.SetActive(on);
                        }
                        if (show) SetRowText(r);
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Money option: {e.Message}"); }
            }

            /// <summary>Friend creating a character for a host's world: no game-mode choice (always normal).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(GUICharacterCreator), "Update")]
            private static void AfterCreatorUpdate(GUICharacterCreator __instance)
            {
                if (!GuestInLobby) return;
                try
                {
                    if (_modeFor != __instance)
                    {
                        _modeFor = __instance;
                        _modeControls.Clear();
                        foreach (var b in __instance.GetComponentsInChildren<UnityEngine.UI.Button>(true))
                        {
                            var ev = b.onClick;
                            for (int k = 0; k < ev.GetPersistentEventCount(); k++)
                            {
                                string m = ev.GetPersistentMethodName(k);
                                if (m == "SelectedGameMode" || m == "ChooseAdvanced") { _modeControls.Add(b.gameObject); break; }
                            }
                        }
                        foreach (var t in __instance.GetComponentsInChildren<UnityEngine.UI.Text>(true))
                            if (t.text != null && (t.text.Contains("โหมด") || t.text.ToLowerInvariant().Contains("mode"))) _modeControls.Add(t.gameObject);
                        foreach (var t in __instance.GetComponentsInChildren<TMPro.TMP_Text>(true))
                            if (t.text != null && (t.text.Contains("โหมด") || t.text.ToLowerInvariant().Contains("mode"))) _modeControls.Add(t.gameObject);
                        if (__instance.EnabledImg != null) _modeControls.Add(__instance.EnabledImg.gameObject);
                        if (__instance.AdvancedSelector != null) _modeControls.Add(__instance.AdvancedSelector);
                        if (__instance.AdvancedIcon != null) _modeControls.Add(__instance.AdvancedIcon);
                        Plugin.Log.LogInfo($"Friend create page: hiding {_modeControls.Count} game-mode controls.");
                    }
                    Santhai.GameMode = 0;
                    foreach (var go in _modeControls) Hide(go);
                }
                catch { }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.SaveGame))]
            private static void AfterSave() => OnGameSaved();
        }
    }

    /// <summary>Drives the periodic character upload.</summary>
    internal class MpWorldsRunner : MonoBehaviour
    {
        private void OnApplicationQuit()
        {
            try { WorldObjectSync.OnHostSaved(); } catch { }
            try { ChestSync.Save(); } catch { }
            try { GroundItemSync.Save(); } catch { }
            PlacedSync.OnQuit();
        }

        private void Update()
        {
            Watchdog.Beat();
            Perf.Frame();
            try { LoadCover.Tick(); } catch { }
            try { Watchdog.CheckInput(); } catch { }
            Watchdog.Step = "MpWorlds"; { long t0 = Perf.T(); try { MpWorlds.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"MP tick: {e.Message}"); } Perf.Add("MpWorlds", t0); }
            Watchdog.Step = "WorldObjectSync"; { long t0 = Perf.T(); try { WorldObjectSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Object records: {e.Message}"); } Perf.Add("WorldObjectSync", t0); }
            Watchdog.Step = "MoneySync"; { long t0 = Perf.T(); try { MoneySync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Shared money: {e.Message}"); } Perf.Add("MoneySync", t0); }
            Watchdog.Step = "ChestSync"; { long t0 = Perf.T(); try { ChestSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Chests: {e.Message}"); } Perf.Add("ChestSync", t0); }
            Watchdog.Step = "GroundItemSync"; { long t0 = Perf.T(); try { GroundItemSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Ground items: {e.Message}"); } Perf.Add("GroundItemSync", t0); }
            Watchdog.Step = "BuffBoxSync"; { long t0 = Perf.T(); try { BuffBoxSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Buff boxes: {e.Message}"); } Perf.Add("BuffBoxSync", t0); }
            Watchdog.Step = "LookSync"; { long t0 = Perf.T(); try { LookSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Looks: {e.Message}"); } Perf.Add("LookSync", t0); }
            Watchdog.Step = "CorpseSync"; { long t0 = Perf.T(); try { CorpseSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Corpses: {e.Message}"); } Perf.Add("CorpseSync", t0); }
            Watchdog.Step = "FxSync"; { long t0 = Perf.T(); try { FxSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Effects: {e.Message}"); } Perf.Add("FxSync", t0); }
            Watchdog.Step = "EffectSync"; { long t0 = Perf.T(); try { EffectSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Action effects: {e.Message}"); } Perf.Add("EffectSync", t0); }
            Watchdog.Step = "HouseLevels"; { long t0 = Perf.T(); try { HouseLevels.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"House levels: {e.Message}"); } Perf.Add("HouseLevels", t0); }
            Watchdog.Step = "HouseYard"; { long t0 = Perf.T(); try { HouseYard.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Yard houses: {e.Message}"); } Perf.Add("HouseYard", t0); }
            Watchdog.Step = "HomeMaps"; { long t0 = Perf.T(); try { HomeMaps.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"House maps: {e.Message}"); } Perf.Add("HomeMaps", t0); }
            Watchdog.Step = "SleepSync"; { long t0 = Perf.T(); try { SleepSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Sleep: {e.Message}"); } Perf.Add("SleepSync", t0); }
            Watchdog.Step = "PickSync"; { long t0 = Perf.T(); try { PickSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Picked things: {e.Message}"); } Perf.Add("PickSync", t0); }
            Watchdog.Step = "CropOwners"; { long t0 = Perf.T(); try { CropOwners.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Crop planters: {e.Message}"); } Perf.Add("CropOwners", t0); }
            Watchdog.Step = "WorldEvents"; { long t0 = Perf.T(); try { WorldEvents.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Host events: {e.Message}"); } Perf.Add("WorldEvents", t0); }
            Watchdog.Step = "BossGate"; { long t0 = Perf.T(); try { BossGate.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Story bosses: {e.Message}"); } Perf.Add("BossGate", t0); }
            Watchdog.Step = "DockBoats"; { long t0 = Perf.T(); try { DockBoats.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Dock boats: {e.Message}"); } Perf.Add("DockBoats", t0); }
            Watchdog.Step = "AnimalSync"; { long t0 = Perf.T(); try { AnimalSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Farm animals: {e.Message}"); } Perf.Add("AnimalSync", t0); }
            Watchdog.Step = "PetCare"; { long t0 = Perf.T(); try { PetCare.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Pet care: {e.Message}"); } Perf.Add("PetCare", t0); }
            Watchdog.Step = "FarmBuildings"; { long t0 = Perf.T(); try { FarmBuildings.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Pens: {e.Message}"); } Perf.Add("FarmBuildings", t0); }
            Watchdog.Step = "StaySync"; { long t0 = Perf.T(); try { StaySync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Stayers: {e.Message}"); } Perf.Add("StaySync", t0); }
            Watchdog.Step = "CombatSync"; { long t0 = Perf.T(); try { CombatSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Combat sync: {e.Message}"); } Perf.Add("CombatSync", t0); }
            Watchdog.Step = "LiveSync"; { long t0 = Perf.T(); try { LiveSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Live objects: {e.Message}"); } Perf.Add("LiveSync", t0); }
            Watchdog.Step = "CropWater"; { long t0 = Perf.T(); try { CropWater.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"Crop water: {e.Message}"); } Perf.Add("CropWater", t0); }
            Watchdog.Step = "PlacedSync"; { long t0 = Perf.T(); try { PlacedSync.Tick(); } catch (Exception e) { Plugin.Log.LogWarning($"World objects: {e.Message}"); } Perf.Add("PlacedSync", t0); }
            Watchdog.Step = "game";
        }
    }
}
