using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Notices when the game stops running (frozen, "not responding") and writes to the log what the mod was doing
    /// last, so a hang that needed a hard close can be traced afterwards.
    /// </summary>
    internal static class Watchdog
    {
        private const int StuckSeconds = 10;

        private static volatile int _frame;
        internal static volatile string Step = "";
        private static volatile string _scene = "";
        private static Thread _thread;

        /// <summary>Every frame, from the main thread.</summary>
        internal static void Beat()
        {
            unchecked { _frame++; }
            if ((_frame & 63) == 0) _scene = SceneManager.GetActiveScene().name + " / " + HomeMaps.Current;
            if (_thread != null) return;
            _thread = new Thread(Watch) { IsBackground = true, Name = "SanthaiCoop watchdog" };
            _thread.Start();
        }

        // ------------------------------------------------------------------ "I press keys but nothing happens"

        private static int _presses;
        private static float _windowFrom;
        private static Vector3 _windowPos;
        private static float _lastDump = -999f;

        /// <summary>
        /// Every frame: many key presses in a few seconds while our character does not move (and no map is loading),
        /// or Ctrl+Shift+D: write down everything that can stop the game from taking input.
        /// </summary>
        private static float _notLoadedSince = -1f;
        private static bool _loadDumped;

        /// <summary>The game shows its loading cover (not loaded) for long while no map is loading: write down why.</summary>
        private static void CheckStuckLoad(PlayerCharacter p)
        {
            bool stuck = !Santhai.GameIsLoaded && !Santhai.IsLoadingScene;
            if (!stuck) { _notLoadedSince = -1f; _loadDumped = false; return; }
            if (_notLoadedSince < 0f) _notLoadedSince = Time.unscaledTime;
            if (_loadDumped || Time.unscaledTime - _notLoadedSince < 20f) return;
            _loadDumped = true;
            try { Plugin.Log.LogWarning("The game has shown 'not loaded' for 20 s with no map loading - state:" + Dump(p)); } catch { }
        }

        // ------------------------------------------------------------------ the game's save
        // A save puts up a spinner with a click blocker ("savegame"), writes everything in 15 steps ("written"), then
        // waits until the map is playable, shows "Game Saved", takes the spinner away and only then counts as done
        // (IsSavedGame). A map change saves first, so that last wait lasts as long as the new map takes to stand -
        // over 12 s now and then: normal, the loading screen is up anyway.

        private static float _saveStart = -1f;   // when the running save began (-1: none of this PlayerManager runs)
        private static string _saveFrom = "";    // who asked for it, in which map
        private static int _savePm;              // the PlayerManager it runs on
        private static int _saveStep = -1;       // its last step done (14 = everything written)
        private static float _playableSince = -1f, _coveredSince = -1f, _menuSince = -1f;
        private static bool _saveSlowLogged;
        private static int _saveFixes;

        /// <summary>The game starts a save (before it runs).</summary>
        internal static void OnSaveStarting(PlayerManager pm)
        {
            string scene = SceneManager.GetActiveScene().name;
            string by = SaveCaller();
            if (_saveStart >= 0f && !pm.IsSavedGame && pm.GetInstanceID() == _savePm)
                Plugin.Log.LogInfo($"Save: a new one ({by} in {scene}) began while the one before still ran ({_saveFrom}, {Time.unscaledTime - _saveStart:0.0} s, step {_saveStep}/14).");
            _saveStart = Time.unscaledTime;
            _saveFrom = $"{by} in {scene}";
            _savePm = pm.GetInstanceID();
            _saveStep = -1;
            _playableSince = _coveredSince = _menuSince = -1f;
            _saveSlowLogged = false;
        }

        internal static void OnSaveStep(int index) => _saveStep = index;

        /// <summary>Who called SaveGame: the first frame below it that is not the save itself (a coroutine shows by its name).</summary>
        private static string SaveCaller()
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(1, false);
                for (int i = 0; i < st.FrameCount && i < 10; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    var t = m?.DeclaringType;
                    if (m == null || t == null || m.Name.Contains("SaveGame") || t == typeof(Watchdog) || t.DeclaringType == typeof(Watchdog)) continue;
                    string n = m.Name;
                    if (n == "MoveNext" && t.Name.StartsWith("<"))
                    {
                        int e = t.Name.IndexOf('>');
                        n = e > 1 ? t.Name.Substring(1, e - 1) : t.Name;
                        t = t.DeclaringType ?? t;
                    }
                    return t.Name + "." + n;
                }
            }
            catch { }
            return "?";
        }

        private static string SaveState()
        {
            var sb = new StringBuilder();
            sb.Append($"began {Time.unscaledTime - _saveStart:0.0} s ago by {_saveFrom}; step {_saveStep}/14; now in {SceneManager.GetActiveScene().name}");
            sb.Append($"; playable={Santhai.IsPlayable} loading scene={Santhai.IsLoadingScene} level={Santhai.IsLoadingLevel} timeScale={Time.timeScale}");
            var gd = Santhai.gameData;
            if (gd != null)
            {
                if (gd.PreloadID != null && gd.PreloadID.Count > 0) sb.Append("; waiting on: ").Append(string.Join(",", gd.PreloadID));
                var covers = new StringBuilder();
                if (gd.PreloadObjects != null) foreach (var g in gd.PreloadObjects) if (g != null && g.activeSelf) covers.Append(' ').Append(g.name);
                if (covers.Length > 0) sb.Append("; covers:").Append(covers);
            }
            var pm = Santhai.playerManager;
            sb.Append($"; player {(pm != null && pm.Player != null ? "here" : "gone")}");
            return sb.ToString();
        }

        /// <summary>Ends a save that nothing will end: its spinner goes and it counts as done.</summary>
        private static void FinishSave(PlayerManager pm, string why, bool warn)
        {
            string msg = $"Save: {why} - finished it ({SaveState()}).";
            if (warn) Plugin.Log.LogWarning(msg); else Plugin.Log.LogInfo(msg);
            try { Santhai.StopWaiting("savegame"); } catch { }
            pm.IsSavedGame = true;
            _saveStart = -1f;
            _playableSince = _coveredSince = _menuSince = -1f;
        }

        private static void CheckStuckSave(PlayerManager pm)
        {
            float now = Time.unscaledTime;
            bool menu = CoopFlow.InMenu;
            if (_saveStart >= 0f && pm.GetInstanceID() != _savePm) _saveStart = -1f; // its PlayerManager went with the map

            if (pm.IsSavedGame || _saveStart < 0f)
            {
                if (pm.IsSavedGame && _saveStart >= 0f)
                {
                    float took = now - _saveStart;
                    if (took > 8f) Plugin.Log.LogInfo($"Save took {took:0.0} s ({_saveFrom}): its last step waits for the map to be playable, and the map was that slow to stand.");
                    _saveStart = -1f;
                }
                // No save of ours runs. In the menu a spinner left behind by one that went with its map still blocks clicks.
                var gd = Santhai.gameData;
                bool spinner = menu && !Santhai.IsLoadingScene && gd != null && gd.PreloadID != null && gd.PreloadID.Contains("savegame");
                if (!spinner) { _menuSince = -1f; return; }
                if (_menuSince < 0f) { _menuSince = now; return; }
                if (now - _menuSince < 1.5f) return;
                _menuSince = -1f;
                Plugin.Log.LogInfo($"Save: back in the menu its spinner was left behind (the save went with the map) - took it away ({SaveStateShort()}).");
                try { Santhai.StopWaiting("savegame"); } catch { }
                return;
            }

            float age = now - _saveStart;
            if (menu)
            {
                // Its map is gone: nothing here lets it finish, and its spinner blocks the menu. (A save made in the
                // menu has no character to write and ends in a frame or two.)
                _playableSince = _coveredSince = -1f;
                bool done = _saveStep >= 14 || pm.Player == null || age >= 10f; // (still writing a character here: let it)
                if (Santhai.IsLoadingScene || !done) { _menuSince = -1f; return; }
                if (_menuSince < 0f) { _menuSince = now; return; }
                if (now - _menuSince >= 1.5f) FinishSave(pm, "back in the menu with a save unfinished", warn: false);
                return;
            }
            _menuSince = -1f;

            if (_saveStep < 14)
            {
                // 15 short steps, under a second: 30 s means it stopped (its spinner would stay up for good)
                if (age >= 30f && !_saveSlowLogged) { _saveSlowLogged = true; FinishSave(pm, "not everything written after 30 s", warn: true); }
                return;
            }
            if (Santhai.IsPlayable)
            {
                // written and the map playable: it ends a frame later - unless its coroutine is gone
                _coveredSince = -1f;
                if (_playableSince < 0f) { _playableSince = now; return; }
                if (now - _playableSince >= 2f) FinishSave(pm, "written and the map playable for 2 s, but it never ended", warn: true);
                return;
            }
            _playableSince = -1f;
            // written, waiting for the map: normal while a map loads. Something covering the screen for long with no
            // map loading (or any wait over 30 s) would keep it waiting for good.
            bool loading = Santhai.IsLoadingScene || Santhai.IsLoadingLevel;
            if (loading && age < 30f) { _coveredSince = -1f; return; }
            if (_coveredSince < 0f) { _coveredSince = now; if (!loading) return; }
            else if (now - _coveredSince < 12f) return;
            _coveredSince = now; // (again in 12 s if still stuck)
            Plugin.Log.LogWarning($"Save: written but waiting behind a cover too long ({SaveState()}): taking the covers away so it can finish.");
            try { Santhai.StopWaiting("savegame"); if (++_saveFixes > 1) Santhai.StopWaiting("all"); } catch (System.Exception e) { Plugin.Log.LogWarning($"Save unstick: {e.Message}"); }
        }

        private static string SaveStateShort()
        {
            var gd = Santhai.gameData;
            return $"in {SceneManager.GetActiveScene().name}, waiting on: {(gd != null && gd.PreloadID != null ? string.Join(",", gd.PreloadID) : "-")}";
        }

        /// <summary>
        /// A save step that fails (an NPC of ours the game doesn't expect...) used to stop the whole save, and a map
        /// change waits for that save: stuck for good. A failing step is written down and the save goes on.
        /// </summary>
        [HarmonyLib.HarmonyPatch]
        private static class SavePatches
        {
            [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.SaveGame))]
            private static void BeforeSave(PlayerManager __instance) { try { OnSaveStarting(__instance); } catch { } }

            [HarmonyLib.HarmonyFinalizer, HarmonyLib.HarmonyPatch(typeof(PlayerManager), "savingHeavyTask")]
            private static System.Exception AfterSaveStep(System.Exception __exception, int index)
            {
                OnSaveStep(index);
                if (__exception != null) Plugin.Log.LogWarning($"Save step {index} failed (the save goes on): {__exception}");
                return null;
            }

            /// <summary>Our copies of other players' NPCs (helpers, pets, followers, stayers) are never saved as this map's.</summary>
            [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(GameSave), "SaveSceneNPC")]
            private static void BeforeSaveNpc()
            {
                try
                {
                    foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                        if (n != null && n.CanSaveData && (n.GetComponent<LiveTarget>() != null || n.GetComponent<StayCopy>() != null || n.transform.root.name.StartsWith("SanthaiCoop")))
                            n.CanSaveData = false;
                }
                catch { }
            }

            [HarmonyLib.HarmonyFinalizer, HarmonyLib.HarmonyPatch(typeof(GameSave), "SaveSceneNPC")]
            private static System.Exception AfterSaveNpc(System.Exception __exception)
            {
                if (__exception != null) Plugin.Log.LogWarning($"Saving this map's NPCs failed (skipped): {__exception.Message}");
                return null;
            }
        }

        internal static void CheckInput()
        {
            var pm0 = Santhai.playerManager;
            if (pm0 != null) try { CheckStuckSave(pm0); } catch { }
            var pm = Santhai.playerManager;
            var p = pm != null ? pm.Player : null;
            if (p != null) CheckStuckLoad(p);
            if (p == null || Santhai.IsLoadingScene) { _presses = 0; return; }
            bool hotkey = (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) &&
                          (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) && Input.GetKeyDown(KeyCode.D);
            if (Time.unscaledTime - _windowFrom > 4f)
            {
                _windowFrom = Time.unscaledTime; _presses = 0; _windowPos = p.transform.position;
            }
            if (Input.anyKeyDown) _presses++;
            bool busy = Santhai.HUD != null && (Safe(() => Santhai.HUD.IsFishingGUI()) == "True" || Safe(() => Santhai.HUD.IsDialogOpenned()) == "True");
            bool stuck = !busy && _presses >= 10 && Vector2.Distance(p.transform.position, _windowPos) < 0.05f; // (fishing / a window open: standing still is normal)
            if ((stuck || hotkey) && Time.unscaledTime - _lastDump > 30f)
            {
                _lastDump = Time.unscaledTime;
                _presses = 0;
                try { Plugin.Log.LogWarning((hotkey ? "State (Ctrl+Shift+D):" : "Keys pressed but our character doesn't move - state:") + Dump(p)); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"State dump: {e}"); }
            }
        }

        private static string Dump(PlayerCharacter p)
        {
            var sb = new StringBuilder();
            var hud = Santhai.HUD;
            sb.Append($"\n  map {_scene}; GameIsLoaded={Santhai.GameIsLoaded} IsPlaying={Santhai.IsPlaying} Santhai.TimeScale={Santhai.TimeScale} Time.timeScale={Time.timeScale} OnSetting={Santhai.OnSetting}");
            sb.Append($"\n  player alive={p.IsAlive} enabled={p.enabled} active={p.gameObject.activeInHierarchy} FreezedTimeTmp={p.FreezedTimeTmp} RestLevel={(p.Status != null ? p.Status.RestLevel : -1)} pos={p.transform.position}");
            var rb = p.GetComponent<Rigidbody2D>();
            if (rb != null) sb.Append($"\n  body {rb.bodyType} simulated={rb.simulated} constraints={rb.constraints} velocity={rb.velocity}");
            var ic = p.GetComponent<PlayerInputController>();
            if (ic != null) sb.Append($"\n  input controller enabled={ic.enabled} IsMustStop={ic.IsMustStop}");
            if (hud != null)
            {
                sb.Append($"\n  HUD dialog={Safe(() => hud.IsDialogOpenned())} drawOptions={hud.IsDrawOptions} fishing={Safe(() => hud.IsFishingGUI())}");
                sb.Append($" inventory={On(hud.inventory1)} map={On(hud.MiniMap)} setting={On(hud.InGameSetting)} quests={On(hud.QuestLoader)} relations={On(hud.RelationshipLoader)} done={On(hud.CompletedThings)} hair={On(hud.HairShop)}");
                if (hud.InGameSetting != null) sb.Append($" console={(hud.InGameSetting.ConsoleObj != null && hud.InGameSetting.ConsoleObj.activeSelf)}");
            }
            var gd = Santhai.gameData;
            if (gd != null) sb.Append($"\n  waiting icon={On(gd.WaitingIcon)} asking popup={On(gd.SanthaiAskingPopup)}");
            sb.Append($"\n  co-op: chat open={CoopChat.BlockGameKeys} controller={MonsterSync.MapController} puppet={MonsterSync.PuppetMode} step='{Step}'");
            // Every true/false and timer on the character (some of them stop it).
            sb.Append("\n  character:");
            for (var t = p.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType != typeof(bool) && f.FieldType != typeof(float)) continue;
                    object v = f.GetValue(p);
                    if (f.FieldType == typeof(float) && System.Math.Abs((float)v) < 0.0001f) continue;
                    sb.Append(' ').Append(f.Name).Append('=').Append(v);
                }
            return sb.ToString();
        }

        private static string On(Component c) => c == null ? "-" : c.gameObject.activeSelf.ToString();
        private static string Safe(System.Func<bool> f) { try { return f().ToString(); } catch { return "?"; } }

        private static void Watch()
        {
            int seen = _frame, still = 0;
            bool reported = false;
            while (true)
            {
                Thread.Sleep(1000);
                int now = _frame;
                if (now != seen)
                {
                    if (reported) Plugin.Log.LogWarning($"Watchdog: the game runs again after {still} s.");
                    seen = now; still = 0; reported = false;
                    continue;
                }
                still++;
                if (!reported && still >= StuckSeconds)
                {
                    reported = true;
                    Plugin.Log.LogWarning($"Watchdog: the game has not drawn a frame for {still} s (map {_scene}). " +
                                          $"Last mod part that started: '{Step}' ('game' = the mod's ticks had all finished).");
                }
            }
        }
    }
}
