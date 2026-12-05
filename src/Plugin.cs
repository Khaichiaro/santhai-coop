using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace SanthaiCoop
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInProcess("Santhai.exe")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.santhaicoop.mod";
        public const string Name = "Santhai Co-op";
        public const string Version = "0.1.0";

        /// <summary>Bumped whenever the network messages change; peers with a different value refuse to play together.</summary>
        public const int ProtocolVersion = 1;

        public const int MaxPlayers = 4;

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyboardShortcut> ToggleKey;

        private void Awake()
        {
            Log = Logger;
            ToggleKey = Config.Bind("General", "ToggleWindow", new KeyboardShortcut(KeyCode.F8),
                "Key that shows / hides the co-op window.");

            // Keep our own object alive across scene loads; BepInEx's manager object can be torn down by some games.
            var host = new GameObject("SanthaiCoop");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<CoopSession>();
            host.AddComponent<CoopUI>();

            Log.LogInfo($"{Name} {Version} loaded (protocol {ProtocolVersion}). Press {ToggleKey.Value} in game.");
        }
    }
}
