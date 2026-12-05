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
        public const string Version = "0.5.1";

        /// <summary>Bumped whenever the network messages change; peers with a different value refuse to play together.</summary>
        public const int ProtocolVersion = 5;

        public const int MinPlayers = 2;
        public const int MaxPlayersCap = 4;

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyboardShortcut> ToggleKey;
        internal static ConfigEntry<bool> AutoHost;
        internal static ConfigEntry<int> MaxPlayersSetting;
        internal static ConfigEntry<bool> FriendsCanJoin;
        internal static ConfigEntry<bool> EchoTest;
        internal static ConfigEntry<bool> AllowCommands;
        internal static ConfigEntry<float> UiScale;

        private void Awake()
        {
            Log = Logger;
            ToggleKey = Config.Bind("General", "ToggleWindow", new KeyboardShortcut(KeyCode.F8),
                "Key that shows / hides the co-op window.");
            AutoHost = Config.Bind("General", "AutoHost", false,
                "true = open your world automatically at startup. false = open it yourself from the Multiplayer button.");
            MaxPlayersSetting = Config.Bind("Host", "MaxPlayers", MaxPlayersCap,
                new ConfigDescription("How many players (including you) can be in your world.", new AcceptableValueRange<int>(MinPlayers, MaxPlayersCap)));
            FriendsCanJoin = Config.Bind("Host", "FriendsCanJoin", true,
                "true = any Steam friend can Join Game from the friends list. false = only friends you invite.");
            AllowCommands = Config.Bind("Host", "AllowCommands", false,
                "true = friends in your world may use chat commands such as /tp (warp to a player). You can always use them yourself.");
            UiScale = Config.Bind("Display", "UiScale", 1f,
                new ConfigDescription("Size of the whole game UI (1 = game default). Also set from the game's settings dialog.",
                    new AcceptableValueRange<float>(0.5f, 1.5f)));
            EchoTest = Config.Bind("Debug", "EchoTest", false,
                "Shows a copy of your own character next to you, sent through the same sync code. For testing without a friend.");

            // Keep our own object alive across scene loads; BepInEx's manager object can be torn down by some games.
            var host = new GameObject("SanthaiCoop");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<CoopSession>();
            host.AddComponent<CoopUI>();
            host.AddComponent<PlayerSync>();
            host.AddComponent<CoopFlow>();
            host.AddComponent<CoopChat>();
            host.AddComponent<WorldSync>();
            host.AddComponent<DisplaySettings>();

            new HarmonyLib.Harmony(Guid).PatchAll(typeof(Plugin).Assembly);

            Log.LogInfo($"{Name} {Version} loaded (protocol {ProtocolVersion}). Press {ToggleKey.Value} in game.");
        }
    }
}
