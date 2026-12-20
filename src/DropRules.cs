using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Why a follower couldn't be left here (the game says only "room is full", or nothing): written to the log.
    /// The game's rules: a map leaves room for MinionDropLimited followers (0 = none), the ones on the map's NPCStayAt
    /// list can always stay, and the map's own NPC list (LevelConfig.NPCS) lets those stay too.
    /// </summary>
    [HarmonyPatch]
    internal static class DropRules
    {
        private static float _lastLog;

        internal static string Here()
        {
            var cfg = Santhai.SceneConfig;
            var at = Object.FindObjectOfType<NPCStayAt>();
            string room = cfg == null ? "?" : cfg.MinionDropLimited.ToString();
            string own = cfg != null && cfg.NPCS != null && cfg.NPCS.Count > 0 ? string.Join(",", cfg.NPCS) : "-";
            return $"room {room}, always for {(at != null && !string.IsNullOrEmpty(at.NPCScene) ? at.NPCScene : "-")}, map's own {own}";
        }

        [HarmonyPostfix, HarmonyPriority(Priority.Last), HarmonyPatch(typeof(GUINPCFollower), nameof(GUINPCFollower.CanDrop))]
        private static void AfterCanDrop(GUINPCFollower __instance, bool __result)
        {
            try
            {
                if (__result || Time.unscaledTime - _lastLog < 1f) return;
                _lastLog = Time.unscaledTime;
                var n = __instance.MyNPC;
                int ours = 0;
                var nm = Santhai.npcManger;
                if (nm != null && nm.FollowerList != null && Santhai.sceneLoader != null)
                    foreach (var f in nm.FollowerList)
                        if (f != null && f.SceneStay == Santhai.sceneLoader.SceneLoaded && f.SceneKey == Santhai.sceneLoader.SceneKey) ours++;
                int all = StaySync.StayingHere(SceneManager.GetActiveScene().name, Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneKey : "");
                Plugin.Log.LogInfo($"Can't leave {(n != null ? n.NPCKey : "?")} in {SceneManager.GetActiveScene().name}: {Here()}; staying here now: ours {ours}, everyone's {all}.");
            }
            catch { }
        }

        /// <summary>The game's second check (silent): the map must leave room, or have it on its own NPC list.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(GUINPCFollower), nameof(GUINPCFollower.Release))]
        private static void BeforeRelease(GUINPCFollower __instance)
        {
            try
            {
                var n = __instance.MyNPC;
                var cfg = Santhai.SceneConfig;
                if (n == null || cfg == null || __instance.NPC == null) return;
                if (cfg.MinionDropLimited > 0 || cfg.HasNPC(n.NPCKey)) return;
                if (Object.FindObjectOfType<NPCStayAt>() == null) return; // (CanDrop says no first, logged above)
                Plugin.Log.LogInfo($"Can't leave {n.NPCKey} in {SceneManager.GetActiveScene().name}: the game lets it through the room check but the map has no room and doesn't list it ({Here()}).");
            }
            catch { }
        }
    }
}
