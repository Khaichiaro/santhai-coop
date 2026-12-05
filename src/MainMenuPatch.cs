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
