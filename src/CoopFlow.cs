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

        public enum ClientStage { None, LeavingOwnWorld, WaitingForHost, ChooseCharacter, InHostWorld }
        public ClientStage Stage { get; private set; } = ClientStage.None;

        // host side
        public bool HostEverEnteredWorld { get; private set; }
        public bool HostJoinable { get; private set; } = true;
        private string _lastSceneData, _lastInWorldData;

        // client side (read from the lobby)
        public bool HostInWorld { get; private set; }
        public string HostScene { get; private set; } = "";
        private CSteamID _lobbySeen = CSteamID.Nil;

        private float _nextTick;

        private void Awake() => Instance = this;

        public static bool InMenu => SceneManager.GetActiveScene().name == MenuScene;

        public static bool LocalInWorld
        {
            get
            {
                var pm = Santhai.playerManager;
                return pm != null && pm.Player != null && !InMenu && !Santhai.IsLoadingScene;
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

        /// <summary>A friend in a lobby may only start a character into the host's world (never their own).</summary>
        public static bool CanStartCharacter(out string whyNot)
        {
            whyNot = null;
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby || s.IsHost) return true;
            var f = Instance;
            if (f != null && f.HostInWorld && !string.IsNullOrEmpty(f.HostScene)) return true;
            whyNot = $"รอ {s.NameOf(s.HostId)} เข้าโลกก่อน แล้วค่อยกดเริ่มเกม (หรือออกจากโลกเพื่อนในหน้า Multiplayer เพื่อเล่นโลกตัวเอง)";
            return false;
        }

        /// <summary>Set when the start button was redirected to the host's map, so the next spawn counts as the host's world.</summary>
        private bool _enteringHostWorld;

        private void Update()
        {
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.3f;

            var s = CoopSession.Instance;
            if (s == null || !s.InLobby)
            {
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
            _lastSceneData = _lastInWorldData = null;
        }

        // ------------------------------------------------------------------ host

        private void TickHost(CoopSession s)
        {
            bool inWorld = LocalInWorld;
            if (inWorld) HostEverEnteredWorld = true;

            string scene = inWorld ? SceneManager.GetActiveScene().name : "";
            string inWorldData = inWorld ? "1" : "0";
            if (scene != _lastSceneData || inWorldData != _lastInWorldData)
            {
                _lastSceneData = scene;
                _lastInWorldData = inWorldData;
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyScene, scene);
                SteamMatchmaking.SetLobbyData(s.Lobby, KeyInWorld, inWorldData);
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
                    if (InMenu) Stage = ClientStage.WaitingForHost; // we went back to the menu: pick again when ready
                    break;
            }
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
                float until = Time.unscaledTime + 10f;
                while (!pm.IsGameSaved && Time.unscaledTime < until) yield return null;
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

            // The game loads whatever map is stored as this character's "staying scene" (that is how
            // "กลับบ้าน ทันที" works); point it at the host's map instead.
            SaveTool.SetString("StayingScene_" + pm.PlayerUID, HostScene);
            if (Santhai.sceneLoader != null) Santhai.sceneLoader.StayingScene = HostScene;
            WorldSync.Instance?.ProtectOwnTime(pm.PlayerUID);
            _enteringHostWorld = true;
            Stage = ClientStage.ChooseCharacter; // next tick in a world = InHostWorld
            _moveNextTo = s.HostId.m_SteamID;
            s.Log($"Entering {s.NameOf(s.HostId)}'s world ({HostScene})...");
        }

        /// <summary>Player to stand next to after our next spawn (entering the host's world, or a /tp to another map).</summary>
        private ulong _moveNextTo;

        /// <summary>Called after our player spawns in a scene.</summary>
        internal void AfterSpawnPlayer()
        {
            if (_moveNextTo == 0) return;
            ulong owner = _moveNextTo;
            _moveNextTo = 0;
            StartCoroutine(MoveNextTo(owner, waitFirst: true));
        }

        private IEnumerator MoveNextTo(ulong owner, bool waitFirst)
        {
            // Let the game finish its own spawn logic first.
            if (waitFirst) yield return new WaitForSecondsRealtime(0.2f);
            float until = Time.unscaledTime + 5f;
            while (Time.unscaledTime < until)
            {
                var pm = Santhai.playerManager;
                if (pm != null && pm.Player != null &&
                    PlayerSync.Instance != null && PlayerSync.Instance.TryGetPlayer(owner, out string scene, out Vector3 pos) &&
                    scene == SceneManager.GetActiveScene().name)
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
            if (s == null || !s.InLobby) { whyNot = "ยังไม่ได้อยู่ในโลกออนไลน์"; return false; }
            if (!s.IsHost && (WorldSync.Instance == null || !WorldSync.Instance.CommandsAllowed))
            { whyNot = "host ยังไม่ได้เปิด \"อนุญาตคำสั่ง\" ในหน้า Multiplayer"; return false; }
            if (!LocalInWorld) { whyNot = "ต้องอยู่ในโลกก่อน"; return false; }
            if (!InSharedWorld) { whyNot = "ต้องเข้าโลกของ host ก่อน (เลือกตัวละครแล้วกดเริ่มเกม)"; return false; }
            return true;
        }

        /// <summary>Warps to another player: same map = instant move, other map = load that map and stand next to them.</summary>
        public bool WarpTo(ulong owner, out string error)
        {
            error = null;
            if (!CanWarp(out error)) return false;
            var s = CoopSession.Instance;
            if (owner == s.Me.m_SteamID) { error = "นั่นคือตัวคุณเอง"; return false; }
            if (PlayerSync.Instance == null || !PlayerSync.Instance.TryGetPlayer(owner, out string scene, out _))
            { error = $"ยังไม่รู้ตำแหน่งของ {s.NameOf(new CSteamID(owner))} (อาจอยู่หน้าเมนู หรืออยู่ในโลกของตัวเอง)"; return false; }

            if (scene == SceneManager.GetActiveScene().name)
            {
                StartCoroutine(MoveNextTo(owner, waitFirst: false));
            }
            else
            {
                _moveNextTo = owner;
                // Same call the game's doors use; an unknown door key just spawns at the map origin, then we move.
                Santhai.playerManager.ChangeScene(scene, 0f, "");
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
                if (!HostEverEnteredWorld) return "เพื่อนเข้ามารอได้ - จะเริ่มเมื่อคุณเข้าโลก";
                return HostJoinable ? "อยู่ในโลก - เพื่อนเข้าได้" : "อยู่หน้าเมนู - ปิดรับคนใหม่จนกว่าจะเข้าโลก";
            }
            switch (Stage)
            {
                case ClientStage.LeavingOwnWorld: return "กำลังเซฟและออกจากโลกของคุณ...";
                case ClientStage.WaitingForHost: return $"รอ {s.NameOf(s.HostId)} เข้าโลก...";
                case ClientStage.ChooseCharacter: return "เลือกหรือสร้างตัวละคร แล้วกดเริ่มเกม";
                case ClientStage.InHostWorld:
                    return HostInWorld ? $"อยู่ในโลกของ {s.NameOf(s.HostId)}" : $"{s.NameOf(s.HostId)} ออกจากโลกไปหน้าเมนู";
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
        private static bool Prefix()
        {
            try
            {
                if (CoopFlow.CanStartCharacter(out string why)) return true;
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
