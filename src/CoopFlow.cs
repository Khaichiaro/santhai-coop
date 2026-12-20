using System.Collections;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// The join flow (Terraria-style):
    /// Host: friends may join the lobby early and wait. Once the host has entered the world, going back to the
    ///       main menu closes the world to NEW joins until the host enters again.
    /// Friend: waits until the host is in the world, then lands on their own character-select screen; the
    ///       character they pick (or create) loads into the host's current map next to the host.
    ///       Items stay on the friend's own character / save and follow it into any world.
    /// </summary>
    internal class CoopFlow : MonoBehaviour
    {
        public static CoopFlow Instance { get; private set; }

        private const string MenuScene = "menu";
        private const string KeyInWorld = "host_in_world";
        private const string KeyScene = "host_scene";
        private const string KeyWorld = "mp_world";
        private const string KeyMoney = "mp_money";

        public enum ClientStage { None, LeavingOwnWorld, WaitingForHost, ChooseCharacter, InHostWorld }
        public ClientStage Stage { get; private set; } = ClientStage.None;

        // host side
        public bool HostEverEnteredWorld { get; private set; }
        public bool HostJoinable { get; private set; } = true;
        private string _lastSceneData, _lastInWorldData;

        // client side (read from the lobby)
        public bool HostInWorld { get; private set; }
        public string HostScene { get; private set; } = "";
        /// <summary>Guest: the host's current multiplayer world UID ("" until the host picks one).</summary>
        public string HostWorldUid { get; private set; } = "";
        /// <summary>Guest: the host's world uses one shared purse.</summary>
        public bool HostSharedMoney { get; private set; }
        private string _lastMoneyData;
        private string _lastWorldData;
        private CSteamID _lobbySeen = CSteamID.Nil;

        private float _nextTick;

        private void Awake() => Instance = this;

        public static bool InMenu => SceneManager.GetActiveScene().name == MenuScene;

        /// <summary>
        /// A map is still loading. Once the new map stands, the game keeps its own "loading" flag up for 3 more
        /// seconds (a guard for itself) while the map is already on screen; the map's monsters and villagers are shared from then on
        /// (else everyone's own villagers and monsters show for those seconds and get swapped for the shared ones in
        /// front of the player).
        /// </summary>
        public static bool Loading => Santhai.IsLoadingScene && (_settled < 0 || SceneManager.GetActiveScene().handle != _settled);

        /// <summary>The map the game's 3-second after-load guard is running for (-1: none).</summary>
        private static int _settled = -1;
        private static bool _wasLoading;

        /// <summary>Every frame: a new load starting forgets the last settled map.</summary>
        private static void TrackLoading()
        {
            bool l = Santhai.IsLoadingScene;
            if (l && !_wasLoading) _settled = -1;
            _wasLoading = l;
            SetLoadBoost(Loading);
        }

        // Faster map loads. Unity builds a map loaded in the background a few milliseconds per frame (by default about
        // 4 ms of each frame, the rest the loading screen's frame rate) and sends textures to the graphics card 2 ms a
        // frame. While a map loads (the loading screen) both get much more of each frame; back to normal once it stands.
        private static bool _boost;
        private static UnityEngine.ThreadPriority _prioWas = UnityEngine.ThreadPriority.BelowNormal;
        private static int _sliceWas = 2;
        private static float _loadStart = -1f;

        private static void SetLoadBoost(bool on)
        {
            if (on && _loadStart < 0f) _loadStart = Time.unscaledTime;
            if (on == _boost) return;
            _boost = on;
            try
            {
                if (on)
                {
                    _prioWas = Application.backgroundLoadingPriority;
                    _sliceWas = QualitySettings.asyncUploadTimeSlice;
                    Application.backgroundLoadingPriority = UnityEngine.ThreadPriority.High;
                    QualitySettings.asyncUploadTimeSlice = Mathf.Max(_sliceWas, 8);
                }
                else
                {
                    Application.backgroundLoadingPriority = _prioWas;
                    QualitySettings.asyncUploadTimeSlice = _sliceWas;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Load boost: {e.Message}"); }
        }

        /// <summary>Once at start: a bigger buffer for sending textures to the graphics card while loading.</summary>
        internal static void SetUploadBuffer()
        {
            try { if (QualitySettings.asyncUploadBufferSize < 16) QualitySettings.asyncUploadBufferSize = 16; } catch { }
        }

        [HarmonyPatch]
        private static class LoadingPatches
        {
            /// <summary>The new map stands; the game starts its 3-second guard: the map counts as loaded for co-op.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(SceneLoader), "loadingSceneDisableDelay")]
            private static void Settled()
            {
                _settled = SceneManager.GetActiveScene().handle;
                string took = _loadStart >= 0f ? $" (loaded in {Time.unscaledTime - _loadStart:0.0} s)" : "";
                _loadStart = -1f;
                SetLoadBoost(false);
                Plugin.Log.LogInfo($"Map {SceneManager.GetActiveScene().name} stands{took}: who controls its monsters/villagers is settled now (the game's 3-second guard runs on).");
                LoadCover.OnMapStands();
            }

            /// <summary>Another map load begins.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.ChangeScene))]
            private static void NewLoad() { _settled = -1; _loadStart = Time.unscaledTime; }
        }

        public static bool LocalInWorld
        {
            get
            {
                var pm = Santhai.playerManager;
                return pm != null && pm.Player != null && !InMenu && !Santhai.IsLoadingScene;
            }
        }

        /// <summary>
        /// Like <see cref="InSharedWorld"/>, but true from the moment the new map stands (not 3 seconds later): who
        /// controls this map's monsters and villagers is settled before they are seen, not after.
        /// </summary>
        public static bool InSharedMap
        {
            get
            {
                var s = CoopSession.Instance;
                var pm = Santhai.playerManager;
                if (s == null || !s.InLobby || pm == null || pm.Player == null || InMenu || Loading) return false;
                return s.IsHost || (Instance != null && Instance.Stage == ClientStage.InHostWorld);
            }
        }

        /// <summary>
        /// True when we are standing in the shared (host's) world: the host in any world of its own, a friend only
        /// after entering the host's world through the join flow. Each player's own world stays private: avatars,
        /// warps and time/rain sync only happen between players for whom this is true.
        /// </summary>
        public static bool InSharedWorld
        {
            get
            {
                var s = CoopSession.Instance;
                if (s == null || !s.InLobby || !LocalInWorld) return false;
                return s.IsHost || (Instance != null && Instance.Stage == ClientStage.InHostWorld);
            }
        }

        /// <summary>
        /// Like <see cref="InSharedWorld"/>, but also true while a map is loading (doors, map loads): we are playing in
        /// the host's world, whatever the loading screen is doing.
        /// </summary>
        public static bool InSharedSession
        {
            get
            {
                var s = CoopSession.Instance;
                if (s == null || !s.InLobby || InMenu || Santhai.playerManager == null) return false;
                return s.IsHost ? MpWorlds.CurrentWorld != null : Instance != null && Instance.Stage == ClientStage.InHostWorld;
            }
        }

        /// <summary>A friend loading into, or playing in, the host's world (also during the first load).</summary>
        public static bool ClientInHostSession
        {
            get
            {
                var s = CoopSession.Instance;
                var f = Instance;
                if (s == null || !s.InLobby || s.IsHost || f == null || Santhai.playerManager == null) return false;
                return f.Stage == ClientStage.InHostWorld || (f.Stage == ClientStage.ChooseCharacter && f._enteringHostWorld);
            }
        }

        /// <summary>A friend in a lobby may only start a character into the host's world (never their own).</summary>
        public static bool CanStartCharacter(out string whyNot)
        {
            whyNot = null;
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby || s.IsHost) return true;
            var f = Instance;
            if (f != null && f.HostInWorld && !string.IsNullOrEmpty(f.HostScene)) return true;
            whyNot = Lang.T($"รอ {s.NameOf(s.HostId)} เข้าโลกก่อน แล้วค่อยกดเริ่มเกม (หรือออกจากโลกเพื่อนในหน้า Multiplayer เพื่อเล่นโลกตัวเอง)", $"Wait for {s.NameOf(s.HostId)} to enter the world, then press Start (or leave your friend's world on the Multiplayer page to play your own)");
            return false;
        }

        /// <summary>Set when the start button was redirected to the host's map, so the next spawn counts as the host's world.</summary>
        private bool _enteringHostWorld;

        private void Update()
        {
            long t0 = Perf.T();
            try { UpdateTimed(); } finally { Perf.Add("CoopFlow", t0); }
        }

        private void UpdateTimed()
        {
            Watchdog.Step = "CoopFlow";
            TrackLoading();
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.3f;

            var s = CoopSession.Instance;
            if (s == null || !s.InLobby)
            {
                // Lost the host (game closed / disconnect / we left) while in their world: back to the menu.
                if (Stage == ClientStage.InHostWorld && !InMenu && !_kicking)
                    KickToMenu(Lang.T("หลุดจากโลกของ host - กลับหน้าเมนู", "Lost the connection to the host's world. Back to the menu"));
                ResetState();
                return;
            }
            if (s.Lobby != _lobbySeen)
            {
                ResetState();
                _lobbySeen = s.Lobby;
            }

            if (s.IsHost) TickHost(s);
            else TickClient(s);
        }

        private void ResetState()
        {
            _lobbySeen = CSteamID.Nil;
            Stage = ClientStage.None;
            HostEverEnteredWorld = false;
            HostJoinable = true;
            HostInWorld = false;
            HostScene = "";
            _enteringHostWorld = false;
            _lastSceneData = _lastInWorldData = _lastWorldData = _lastMoneyData = null;
            HostSharedMoney = false;
            HostWorldUid = "";
        }

        // ------------------------------------------------------------------ host

        private void TickHost(CoopSession s)
        {
            // Changing maps (loading / saving screens) still counts as "in the world": only the main menu closes it.
            if (LocalInWorld) HostEverEnteredWorld = true;
            bool inWorld = HostEverEnteredWorld && !InMenu;

            string scene = LocalInWorld ? SceneManager.GetActiveScene().name : (inWorld ? _lastSceneData ?? "" : "");
            string inWorldData = inWorld ? "1" : "0";
            if (scene != _lastSceneData || inWorldData != _lastInWorldData)
            {
                // Back to the main menu: tell friends straight away (lobby data can take a few seconds to arrive).
                if (_lastInWorldData == "1" && inWorldData == "0")
                    s.Broadcast(new[] { (byte)MsgType.WorldClosed }, reliable: true);
                _lastSceneData = scene;
                _lastInWorldData = inWorldData;
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyScene, scene);
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyInWorld, inWorldData);
            }
            if (MpWorlds.CurrentWorldUid != _lastWorldData)
            {
                _lastWorldData = MpWorlds.CurrentWorldUid;
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyWorld, _lastWorldData ?? "");
            }
            string money = MpWorlds.CurrentWorld != null && MpWorlds.CurrentWorld.SharedMoney ? "1" : "0";
            if (money != _lastMoneyData)
            {
                _lastMoneyData = money;
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyMoney, money);
            }

            // Early joins are fine (they wait); after the first entry, the main menu means "closed to new players".
            bool joinable = !HostEverEnteredWorld || inWorld;
            if (joinable != HostJoinable)
            {
                HostJoinable = joinable;
                SteamMatchmaking.SetLobbyJoinable(s.Lobby, joinable);
                s.UpdateRichPresence(joinable);
                s.Log(joinable ? "World open to new players again." : "Back in the main menu: world closed to new players until you enter it again.");
            }
        }

        // ------------------------------------------------------------------ client

        private void TickClient(CoopSession s)
        {
            HostInWorld = SteamMatchmaking.GetLobbyData(s.Lobby, KeyInWorld) == "1";
            HostScene = SteamMatchmaking.GetLobbyData(s.Lobby, KeyScene) ?? "";
            HostWorldUid = SteamMatchmaking.GetLobbyData(s.Lobby, KeyWorld) ?? "";
            HostSharedMoney = SteamMatchmaking.GetLobbyData(s.Lobby, KeyMoney) == "1";

            switch (Stage)
            {
                case ClientStage.None:
                    // Accepted the invite while playing our own world: save and go back to the menu first.
                    if (LocalInWorld) BeginLeaveOwnWorld(s);
                    else Stage = ClientStage.WaitingForHost;
                    break;

                case ClientStage.LeavingOwnWorld:
                    if (InMenu && !Santhai.IsLoadingScene) Stage = ClientStage.WaitingForHost;
                    break;

                case ClientStage.WaitingForHost:
                    // Somehow in our own world while joined (e.g. started before the block applied): leave it.
                    if (LocalInWorld && !_enteringHostWorld) { BeginLeaveOwnWorld(s); break; }
                    if (HostInWorld && InMenu && !Santhai.IsLoadingScene && OpenCharacterSelect())
                    {
                        Stage = ClientStage.ChooseCharacter;
                        s.Log($"{s.NameOf(s.HostId)} is in the world: pick or create your character, then press Start.");
                    }
                    break;

                case ClientStage.ChooseCharacter:
                    if (LocalInWorld)
                    {
                        if (_enteringHostWorld) { _enteringHostWorld = false; Stage = ClientStage.InHostWorld; }
                        else BeginLeaveOwnWorld(s);
                    }
                    else if (!HostInWorld && !Santhai.IsLoadingScene && !_enteringHostWorld) Stage = ClientStage.WaitingForHost;
                    break;

                case ClientStage.InHostWorld:
                    if (InMenu) { Stage = ClientStage.WaitingForHost; _hostGoneSince = -1f; break; } // pick again when ready
                    // The host went back to the main menu: their world is closed, so we leave it too.
                    if (HostInWorld) _hostGoneSince = -1f;
                    else if (_hostGoneSince < 0f) _hostGoneSince = Time.unscaledTime;
                    else if (Time.unscaledTime - _hostGoneSince > 2f && !InMenu && !_kicking)
                    {
                        KickToMenu(Lang.T($"{s.NameOf(s.HostId)} ออกจากโลกแล้ว - กลับหน้าเมนู", $"{s.NameOf(s.HostId)} left the world. Back to the menu"));
                        Stage = ClientStage.LeavingOwnWorld;
                    }
                    break;
            }
        }

        private float _hostGoneSince = -1f;

        /// <summary>Friend: the host went back to the main menu (its world is closed).</summary>
        internal void OnWorldClosed()
        {
            var s = CoopSession.Instance;
            if (s == null || Stage != ClientStage.InHostWorld || InMenu || _kicking) return;
            KickToMenu(Lang.T($"{s.NameOf(s.HostId)} ออกจากโลกแล้ว - กลับหน้าเมนู", $"{s.NameOf(s.HostId)} left the world. Back to the menu"));
            Stage = ClientStage.LeavingOwnWorld;
        }
        private bool _kicking;

        /// <summary>Friend: the host's world closed under us. Save, say why, and go back to the main menu.</summary>
        private void KickToMenu(string why)
        {
            _kicking = true;
            CoopSession.Instance?.Log(why);
            try { Santhai.WarningBadge(why, "", 8f); } catch { }
            CoopChat.Instance?.System(why);
            StartCoroutine(KickRoutine());
        }

        private IEnumerator KickRoutine()
        {
            yield return LeaveOwnWorld();
            float until = Time.unscaledTime + 15f;
            while (!InMenu && Time.unscaledTime < until) yield return null;
            _kicking = false;
        }

        private void BeginLeaveOwnWorld(CoopSession s)
        {
            Stage = ClientStage.LeavingOwnWorld;
            _enteringHostWorld = false;
            s.Log("Joining a friend's world: saving your own world and returning to the main menu...");
            StartCoroutine(LeaveOwnWorld());
        }

        private IEnumerator LeaveOwnWorld()
        {
            var pm = Santhai.playerManager;
            if (pm != null)
            {
                pm.IsGameSaved = false;
                pm.SaveGame();
                // the whole save: written, then its last step (its "saving" cover goes, the cloud copy) - leaving the
                // map in between cut that step off and its cover stayed up over the menu (until the 12 s watchdog)
                float until = Time.unscaledTime + 10f;
                while (!pm.IsSavedGame && Time.unscaledTime < until) yield return null;
                if (!pm.IsSavedGame)
                {
                    Plugin.Log.LogInfo($"Leaving: the save {(pm.IsGameSaved ? "is written but its last step still waits" : "isn't written yet")} after 10 s - finishing it here.");
                    try { Santhai.StopWaiting("savegame"); } catch { }
                    if (pm.IsGameSaved) pm.IsSavedGame = true;
                }
                yield return new WaitForSecondsRealtime(0.5f);
                MpWorlds.UploadNow(); // our character in the host's world, as just saved
            }
            Santhai.IsLoadingScene = true;
            yield return new WaitForSecondsRealtime(0.3f);
            Santhai.BackToMainmenuScene();
        }

        private static bool OpenCharacterSelect()
        {
            var menu = FindObjectOfType<GUIMainmenu>();
            if (menu == null) return false;
            // Busy creating a new character: leave them there (creating it leads to the start page anyway).
            var creator = FindObjectOfType<GUICharacterCreator>();
            if (creator != null && creator.isActiveAndEnabled) return true;
            menu.OpenPage("Start");
            return true;
        }

        /// <summary>Called right before the game loads the chosen character's world.</summary>
        internal void BeforeEnterGame()
        {
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby || s.IsHost || !HostInWorld || string.IsNullOrEmpty(HostScene)) return;
            var pm = Santhai.playerManager;
            if (pm == null) return;

            WorldSync.Instance?.ProtectOwnTime(pm.PlayerUID);
            _enteringHostWorld = true;
            Stage = ClientStage.ChooseCharacter; // next tick in a world = InHostWorld

            // A character that already played in this world comes back where it was saved (the game's own staying
            // scene, or home if "กลับบ้าน ทันที" is ticked). Only a brand-new one starts next to the host.
            string saved = Santhai.sceneLoader != null ? Santhai.sceneLoader.StayingScene : "";
            if (string.IsNullOrEmpty(saved)) saved = SaveTool.GetString("StayingScene_" + pm.PlayerUID, "");
            bool returning = MpWorlds.GuestOf(pm.PlayerUID) != null && !Santhai.IsNewPlayer && !string.IsNullOrEmpty(saved);
            if (returning)
            {
                _moveNextTo = 0;
                _returnTo = MpWorlds.TryGetExactSpot(pm.PlayerUID, saved, out var spot) ? spot : (Vector2?)null;
                _returnScene = saved;
                s.Log($"Entering {s.NameOf(s.HostId)}'s world where you left off ({saved})...");
                return;
            }

            // A brand-new character starts at home like in the game (home is the same map in the host's world).
            EnteredAsNewCharacter = Santhai.IsNewPlayer;
            if (Santhai.IsNewPlayer)
            {
                _moveNextTo = 0;
                s.Log($"Entering {s.NameOf(s.HostId)}'s world: new character starts at home.");
                return;
            }

            // The game loads whatever map is stored as this character's "staying scene"; point it at the host's map.
            SaveTool.SetString("StayingScene_" + pm.PlayerUID, HostScene);
            if (Santhai.sceneLoader != null) Santhai.sceneLoader.StayingScene = HostScene;
            _moveNextTo = s.HostId.m_SteamID;
            s.Log($"Entering {s.NameOf(s.HostId)}'s world ({HostScene})...");
        }

        /// <summary>Guest: the character we are entering the host's world with was just created.</summary>
        public static bool EnteredAsNewCharacter;

        /// <summary>Player to stand next to after our next spawn (entering the host's world, or a /tp to another map).</summary>
        private ulong _moveNextTo;

        /// <summary>Returning friend: the exact spot it was saved at (the game alone would use the last door).</summary>
        private Vector2? _returnTo;
        private string _returnScene;

        /// <summary>Called after our player spawns in a scene.</summary>
        internal void AfterSpawnPlayer()
        {
            if (_returnTo.HasValue)
            {
                var spot = _returnTo.Value;
                _returnTo = null;
                if (SceneManager.GetActiveScene().name == _returnScene) StartCoroutine(PlaceAt(spot));
            }
            if (_moveNextTo == 0) return;
            ulong owner = _moveNextTo;
            _moveNextTo = 0;
            StartCoroutine(MoveNextTo(owner, waitFirst: true));
        }

        private IEnumerator PlaceAt(Vector2 spot)
        {
            yield return new WaitForSecondsRealtime(0.3f); // after the game's own spawn logic
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null) yield break;
            var target = new Vector3(spot.x, spot.y + 0.2f, pm.Player.transform.position.z);
            var t = pm.Player.transform.parent != null ? pm.Player.transform.parent : pm.Player.transform;
            t.position = target;
            var rb = pm.Player.GetComponent<Rigidbody2D>();
            if (rb != null) { rb.position = target; rb.velocity = Vector2.zero; }
            CoopSession.Instance?.Log("Back where you left off.");
        }

        private IEnumerator MoveNextTo(ulong owner, bool waitFirst)
        {
            // Let the game finish its own spawn logic first.
            if (waitFirst) yield return new WaitForSecondsRealtime(0.2f);
            float until = Time.unscaledTime + 15f; // slow machines can take a while to hear where the other player is
            while (Time.unscaledTime < until)
            {
                var pm = Santhai.playerManager;
                if (pm != null && pm.Player != null &&
                    PlayerSync.Instance != null && PlayerSync.Instance.TryGetPlayer(owner, out string scene, out Vector3 pos) &&
                    scene == HomeMaps.Current)
                {
                    var target = pos + new Vector3(0.8f, 0.2f, 0f);
                    var t = pm.Player.transform.parent != null ? pm.Player.transform.parent : pm.Player.transform;
                    t.position = target;
                    var rb = pm.Player.GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.position = target; rb.velocity = Vector2.zero; }
                    yield break;
                }
                yield return new WaitForSecondsRealtime(0.25f);
            }
            Plugin.Log.LogWarning("Could not find that player's position; staying at the map's spawn point.");
        }

        // ------------------------------------------------------------------ warp (/tp)

        /// <summary>True if this player may warp right now (host always; friends only when the host allows commands).</summary>
        public static bool CanWarp(out string whyNot)
        {
            whyNot = null;
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby) { whyNot = Lang.T("ยังไม่ได้อยู่ในโลกออนไลน์", "Not in an online world"); return false; }
            if (!s.IsHost && (WorldSync.Instance == null || !WorldSync.Instance.CommandsAllowed))
            { whyNot = Lang.T("host ยังไม่ได้เปิด \"อนุญาตคำสั่ง\" ในหน้า Multiplayer", "The host hasn't turned on \"Allow commands\" on the Multiplayer page"); return false; }
            if (!LocalInWorld) { whyNot = Lang.T("ต้องอยู่ในโลกก่อน", "Enter the world first"); return false; }
            if (!InSharedWorld) { whyNot = Lang.T("ต้องเข้าโลกของ host ก่อน (เลือกตัวละครแล้วกดเริ่มเกม)", "Enter the host's world first (pick a character and press Start)"); return false; }
            return true;
        }

        /// <summary>Warps to another player: same map = instant move, other map = load that map and stand next to them.</summary>
        public bool WarpTo(ulong owner, out string error)
        {
            error = null;
            if (!CanWarp(out error)) return false;
            var s = CoopSession.Instance;
            if (owner == s.Me.m_SteamID) { error = Lang.T("นั่นคือตัวคุณเอง", "That's you"); return false; }
            if (PlayerSync.Instance == null || !PlayerSync.Instance.TryGetPlayer(owner, out string scene, out _))
            { error = Lang.T($"ยังไม่รู้ตำแหน่งของ {s.NameOf(new CSteamID(owner))} (อาจอยู่หน้าเมนู หรืออยู่ในโลกของตัวเอง)", $"Don't know where {s.NameOf(new CSteamID(owner))} is yet (maybe on the menu or in their own world)"); return false; }

            if (scene == HomeMaps.Current)
            {
                StartCoroutine(MoveNextTo(owner, waitFirst: false));
            }
            else
            {
                _moveNextTo = owner;
                // Same call the game's doors use; an unknown door key just spawns at the map origin, then we move.
                // (into a pen: its building's key, or it would be no pen in particular)
                Santhai.playerManager.ChangeScene(HomeMaps.PrepareLoad(scene), 0f, FarmBuildings.PenKeyOfPlayer(owner, scene));
            }
            s.Log($"Warping to {s.NameOf(new CSteamID(owner))} ({scene})");
            return true;
        }

        // ------------------------------------------------------------------ status text (panel, F8, banner)

        public string StatusLine(CoopSession s)
        {
            if (s == null || !s.InLobby) return "";
            if (s.IsHost)
            {
                if (!HostEverEnteredWorld) return Lang.T("เพื่อนเข้ามารอได้ - จะเริ่มเมื่อคุณเข้าโลก", "Friends can join and wait. It starts when you enter the world");
                return HostJoinable ? Lang.T("อยู่ในโลก - เพื่อนเข้าได้", "In the world. Friends can join") : Lang.T("อยู่หน้าเมนู - ปิดรับคนใหม่จนกว่าจะเข้าโลก", "On the menu. No new players until you enter the world");
            }
            switch (Stage)
            {
                case ClientStage.LeavingOwnWorld: return Lang.T("กำลังเซฟและออกจากโลกของคุณ...", "Saving and leaving your world...");
                case ClientStage.WaitingForHost: return Lang.T($"รอ {s.NameOf(s.HostId)} เข้าโลก...", $"Waiting for {s.NameOf(s.HostId)} to enter the world...");
                case ClientStage.ChooseCharacter: return Lang.T("เลือกหรือสร้างตัวละคร แล้วกดเริ่มเกม", "Pick or create a character, then press Start");
                case ClientStage.InHostWorld:
                    return HostInWorld ? Lang.T($"อยู่ในโลกของ {s.NameOf(s.HostId)}", $"In {s.NameOf(s.HostId)}'s world") : Lang.T($"{s.NameOf(s.HostId)} ออกจากโลกไปหน้าเมนู", $"{s.NameOf(s.HostId)} left the world for the menu");
            }
            return "";
        }

        private GUIStyle _banner, _bannerBg;
        private Texture2D _bg;

        private void OnGUI()
        {
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby || s.IsHost) return;
            if (Stage != ClientStage.WaitingForHost && Stage != ClientStage.ChooseCharacter && Stage != ClientStage.LeavingOwnWorld) return;

            if (_banner == null || _banner.font != CoopUI.GameFont)
            {
                _banner = new GUIStyle(GUI.skin.label) { font = CoopUI.GameFont, alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
                _banner.normal.textColor = new Color(1f, 0.93f, 0.75f);
                if (_bg == null)
                {
                    _bg = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                    _bg.SetPixel(0, 0, new Color(0.17f, 0.12f, 0.09f, 0.92f));
                    _bg.Apply();
                }
                _bannerBg = new GUIStyle { normal = { background = _bg } };
            }
            float scale = Screen.height / 1080f * DisplaySettings.UiScale;
            _banner.fontSize = Mathf.RoundToInt(26 * scale);
            var rect = new Rect(Screen.width / 2f - 420 * scale, 14 * scale, 840 * scale, 52 * scale);
            GUI.depth = -1000;
            GUI.Box(rect, GUIContent.none, _bannerBg);
            GUI.Label(rect, "Multiplayer: " + StatusLine(s), _banner);
        }
    }

    /// <summary>Host heading back to the main menu: tell friends right away, before the menu even starts loading.</summary>
    [HarmonyPatch(typeof(GameData), nameof(GameData.BackToMenu))]
    internal static class HostBackToMenuPatch
    {
        private static void Prefix()
        {
            try
            {
                var s = CoopSession.Instance;
                if (s != null && s.InLobby && s.IsHost && CoopFlow.LocalInWorld)
                    s.Broadcast(new[] { (byte)MsgType.WorldClosed }, reliable: true);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"World-closed notice failed: {e.Message}"); }
        }
    }

    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.EnterGame))]
    internal static class EnterGamePatch
    {
        private static void Prefix()
        {
            try { CoopFlow.Instance?.BeforeEnterGame(); }
            catch (System.Exception e) { Plugin.Log.LogError($"EnterGame redirect failed: {e}"); }
        }
    }

    /// <summary>
    /// The character-select "เริ่มเกม" button. While joined to a friend's lobby it may only take you into the
    /// host's world: block it (with a message) until the host is in their world.
    /// </summary>
    [HarmonyPatch(typeof(GUICharacterStart), nameof(GUICharacterStart.StartGame))]
    internal static class StartGameGatePatch
    {
        private static bool Prefix(GUICharacterStart __instance)
        {
            try
            {
                string why = null;
                var list = __instance.CharacterList;
                int i = __instance.indexPreview;
                string uid = list != null && i >= 0 && i < list.Length ? list[i].UID : null;
                bool ok = CoopFlow.CanStartCharacter(out why) && (uid == null || MpWorlds.BeforeStart(uid, out why));
                if (ok) return true;
                Santhai.WarningBadge(why, "", 6f);
                CoopChat.Instance?.System(why);
                return false;
            }
            catch (System.Exception e) { Plugin.Log.LogError($"Start gate failed: {e}"); return true; }
        }
    }

    [HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.SpawnPlayer))]
    internal static class SpawnPlayerPatch
    {
        private static void Postfix()
        {
            try { CoopFlow.Instance?.AfterSpawnPlayer(); }
            catch (System.Exception e) { Plugin.Log.LogError($"Move next to host failed: {e}"); }
        }
    }
}
