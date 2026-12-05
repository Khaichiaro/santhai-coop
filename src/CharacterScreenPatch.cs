using HarmonyLib;

namespace SanthaiCoop
{
    /// <summary>Adds the Multiplayer button every time the create-character page (MainMenu / CreateCharacter) opens.</summary>
    [HarmonyPatch(typeof(GUICharacterCreator), "OnEnable")]
    internal static class CharacterScreenPatch
    {
        private static void Postfix(GUICharacterCreator __instance)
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
