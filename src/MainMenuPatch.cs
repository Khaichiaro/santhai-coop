using HarmonyLib;

namespace SanthaiCoop
{
    /// <summary>Adds the Multiplayer button to the main menu's front page when the menu scene starts.</summary>
    [HarmonyPatch(typeof(GUIMainmenu), "OnEnable")]
    internal static class MainMenuPatch
    {
        private static void Postfix(GUIMainmenu __instance)
        {
            try
            {
                MultiplayerMenu.Inject(__instance);
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogError($"Could not add the Multiplayer button: {e}");
            }
        }
    }
}

namespace SanthaiCoop
{
    /// <summary>
    /// "Co-op Developed By Khaichiaro" under every one of the game's version lines ("Santhai 6.1e By ..."): each page
    /// that shows one has its own copy with the game's GameVersion script on it, so the line is hung under each copy
    /// when it starts (it then goes wherever that copy goes and shows whenever it shows).
    /// </summary>
    [HarmonyPatch(typeof(GameVersion), "Start")]
    internal static class CreditLinePatch
    {
        private static void Postfix(GameVersion __instance)
        {
            try
            {
                if (__instance == null || string.IsNullOrEmpty(__instance.TextShow) ||
                    __instance.TextShow.IndexOf(" By ", System.StringComparison.OrdinalIgnoreCase) < 0) return;
                var text = __instance.GetComponent<UnityEngine.UI.Text>();
                if (text == null) return;
                string path = __instance.name;
                for (var t = __instance.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
                Plugin.Log.LogInfo($"Credit line: {MultiplayerMenu.AddCredit(text)} ({path})");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("Credit line: " + e.Message); }
        }
    }
}

namespace SanthaiCoop
{
    /// <summary>The front page's settings window (the gear): our Mods button under the game's คุณภาพ.</summary>
    [HarmonyLib.HarmonyPatch(typeof(GUIOptionMenu), "OnEnable")]
    internal static class OptionMenuModsPatch
    {
        private static void Postfix(GUIOptionMenu __instance) => MultiplayerMenu.AddModsToOptions(__instance);
    }
}
