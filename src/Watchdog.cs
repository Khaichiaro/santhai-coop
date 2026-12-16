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

        private static float _saveSince = -1f;
        private static int _saveFixes;

        /// <summary>
        /// The game's save waits, after writing everything, until nothing covers the screen. A save started while
        /// something else covered it (the host's save arriving during a map change...) could wait forever behind its own
        /// "saving" cover. Once the save is written and it still waits, the cover goes and the save finishes.
        /// </summary>
        private static void CheckStuckSave(PlayerManager pm)
        {
            if (pm.IsSavedGame) { _saveSince = -1f; return; }
            if (_saveSince < 0f) { _saveSince = Time.unscaledTime; return; }
            if (Time.unscaledTime - _saveSince < 12f || !pm.IsGameSaved) return;
            _saveSince = Time.unscaledTime; // (again in 12 s if still stuck)
            var gd = Santhai.gameData;
            var sb = new StringBuilder();
            if (gd != null && gd.PreloadObjects != null) foreach (var g in gd.PreloadObjects) if (g != null && g.activeSelf) sb.Append(' ').Append(g.name);
            Plugin.Log.LogWarning($"Save written but still waiting after 12 s (IsPlayable={Santhai.IsPlayable}, timeScale={Time.timeScale}, covers:{sb}): taking the covers away so it can finish.");
            try { Santhai.StopWaiting("savegame"); if (++_saveFixes > 1 || !Santhai.IsPlayable) Santhai.StopWaiting("all"); } catch (System.Exception e) { Plugin.Log.LogWarning($"Save unstick: {e.Message}"); }
        }

        /// <summary>
        /// A save step that fails (an NPC of ours the game doesn't expect...) used to stop the whole save, and a map
        /// change waits for that save: stuck for good. A failing step is written down and the save goes on.
        /// </summary>
        [HarmonyLib.HarmonyPatch]
        private static class SavePatches
        {
            [HarmonyLib.HarmonyFinalizer, HarmonyLib.HarmonyPatch(typeof(PlayerManager), "savingHeavyTask")]
            private static System.Exception AfterSaveStep(System.Exception __exception, int index)
            {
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
