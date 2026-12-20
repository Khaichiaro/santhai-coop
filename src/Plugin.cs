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
        public const string Version = "0.25.44";
        internal static BepInEx.Configuration.ConfigFile Cfg; // (for the Mods page)

        /// <summary>Bumped whenever the network messages change; peers with a different value refuse to play together.</summary>
        public const int ProtocolVersion = 80;

        public const int MinPlayers = 2;
        public const int MaxPlayersCap = 4;

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyboardShortcut> ToggleKey;
        internal static ConfigEntry<bool> AutoHost;
        internal static ConfigEntry<bool> SharedMoneyDefault;
        internal static ConfigEntry<bool> HouseNearDefault;
        internal static ConfigEntry<int> WaterHoursDefault;
        internal static ConfigEntry<bool> SpouseCopiesDefault;
        internal static ConfigEntry<float> HouseGap;
        internal static ConfigEntry<int> MaxPlayersSetting;
        internal static ConfigEntry<bool> FriendsCanJoin;
        internal static ConfigEntry<bool> EchoTest;
        internal static ConfigEntry<bool> DebugMode;
        internal static ConfigEntry<bool> DebugUnlocked;
        internal static ConfigEntry<bool> AllowCommands;
        internal static ConfigEntry<float> UiScale;
        internal static ConfigEntry<float> FriendVolume;
        internal static ConfigEntry<bool> LoadCoverOn;
        internal static ConfigEntry<bool> QuietGameLogs;
        internal static ConfigEntry<bool> SharedScans;
        internal static ConfigEntry<bool> FastGroundItems;

        private void Awake()
        {
            Log = Logger;
            ToggleKey = Config.Bind("General", "ToggleWindow", new KeyboardShortcut(KeyCode.F8),
                "Key that shows / hides the co-op window.");
            AutoHost = Config.Bind("General", "AutoHost", false,
                "true = open your world automatically at startup. false = open it yourself from the Multiplayer button.");
            SharedMoneyDefault = Config.Bind("Host", "SharedMoneyForNewWorlds", false,
                "Money mode for NEW multiplayer worlds: true = one shared purse, false = each character keeps its own money.");
            HouseNearDefault = Config.Bind("Host", "HousesNearForNewWorlds", true,
                "House layout for NEW multiplayer worlds: true = everyone's house side by side in one yard, false = each player has their own yard (warps between them).");
            WaterHoursDefault = Config.Bind("Host", "WaterHoursForNewWorlds", 0,
                "Crops for NEW multiplayer worlds: a watered crop takes at least this many game hours to dry (0 = as the game does it, up to 24).");
            SpouseCopiesDefault = Config.Bind("Host", "SpouseCopiesForNewWorlds", false,
                "Chef J / Chin in NEW multiplayer worlds: true = each player has their own (everyone can marry theirs), false = one of each in the world (a wedding takes it from whoever had it).");
            HouseGap = Config.Bind("Host", "HouseGap", 10f,
                "Houses side by side: free space between two houses in the yard (for coops, fences, upgrades). Squeezed if the yard is too short.");
            MaxPlayersSetting = Config.Bind("Host", "MaxPlayers", MaxPlayersCap,
                new ConfigDescription("How many players (including you) can be in your world.", new AcceptableValueRange<int>(MinPlayers, MaxPlayersCap)));
            FriendsCanJoin = Config.Bind("Host", "FriendsCanJoin", true,
                "true = any Steam friend can Join Game from the friends list. false = only friends you invite.");
            AllowCommands = Config.Bind("Host", "AllowCommands", false,
                "true = friends in your world may use chat commands such as /tp (warp to a player). You can always use them yourself.");
            UiScale = Config.Bind("Display", "UiScale", 1f,
                new ConfigDescription("Size of the whole game UI (1 = game default). Also set from the game's settings dialog.",
                    new AcceptableValueRange<float>(0.5f, 1.5f)));
            FriendVolume = Config.Bind("Display", "FriendSoundVolume", 0.5f,
                "How loud other players' sounds are (0-1), on top of the game's effects volume. Settings dialog: Friends' Sounds.");
            LoadCoverOn = Config.Bind("Display", "BlackScreenAfterLoad", true,
                "true = with friends in the world, the screen stays black after a map load until everyone's villagers, monsters and things are in place (about 3.5 s). false = no black screen.");
            QuietGameLogs = Config.Bind("Performance", "QuietGameLogs", true,
                "true = the game's info lines (about 50 every frame) are not written to Unity's log; warnings and errors still are. false = as the game does it.");
            SharedScans = Config.Bind("Performance", "SharedScans", true,
                "true = game code that looks through every object of a kind every frame (sprinklers, button pop-ups, quest arrow, NPC buffs, turrets) shares one look-up, renewed 4 times a second. false = as the game does it.");
            FastGroundItems = Config.Bind("Performance", "FastGroundItems", true,
                "true = items on the ground do the same thing without the per-frame waste, and items in a pile settle instead of trembling forever. false = as the game does it.");
            // (faster map loads are always on)
            CoopFlow.SetUploadBuffer();
            GamePerf.Init();
            ForgetOldSettings();
            DebugMode = Config.Bind("Debug", "DebugMode", false,
                "true = show the debug window (money, level, points, job) while playing. Also ticked in the F8 window.");
            EchoTest = Config.Bind("Debug", "EchoTest", false,
                "Shows a copy of your own character next to you, sent through the same sync code. For testing without a friend.");
            DebugUnlocked = Config.Bind("Debug", "Unlocked", false, "Chat command /ilovekhaichiaro=true or =false.");
            if (!DebugUnlocked.Value) { DebugMode.Value = false; EchoTest.Value = false; }

            Cfg = Config;

            // Keep our own object alive across scene loads; BepInEx's manager object can be torn down by some games.
            var host = new GameObject("SanthaiCoop");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<CoopSession>();
            host.AddComponent<CoopUI>();
            host.AddComponent<DebugPanel>();
            HouseYard.Init();
            host.AddComponent<PlayerSync>();
            host.AddComponent<CoopFlow>();
            host.AddComponent<CoopChat>();
            host.AddComponent<WorldSync>();
            host.AddComponent<DisplaySettings>();
            host.AddComponent<MonsterSync>();
            host.AddComponent<MpWorldsRunner>();
            host.AddComponent<VillagerSync>();
            host.AddComponent<QuestDump>();
            host.AddComponent<MapRenderFix>();
            host.AddComponent<ModsWindow>(); // the Mods folder loads from it, one frame later

            // Patch class by class: if the game changes and one hook can't be found, only that feature is lost.
            var harmony = new HarmonyLib.Harmony(Guid);
            int failed = 0;
            foreach (var type in HarmonyLib.AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
            {
                try { harmony.CreateClassProcessor(type).Patch(); }
                catch (System.Exception e) { failed++; Log.LogWarning($"Could not hook {type.Name}: {e.GetBaseException().Message}"); }
            }
            if (failed > 0) Log.LogWarning($"{failed} hook group(s) failed; the rest of the mod still works.");

            Log.LogInfo($"{Name} {Version} loaded (protocol {ProtocolVersion}). Press {ToggleKey.Value} in game.");
        }

        /// <summary>Settings that are gone (faster map loads are always on now): take them out of the .cfg file too.</summary>
        private void ForgetOldSettings()
        {
            try
            {
                var prop = HarmonyLib.AccessTools.Property(typeof(BepInEx.Configuration.ConfigFile), "OrphanedEntries");
                if (!(prop?.GetValue(Config, null) is System.Collections.Generic.Dictionary<BepInEx.Configuration.ConfigDefinition, string> orphans)) return;
                int n = 0;
                foreach (var key in new[] { ("Display", "FastLoading") })
                    if (orphans.Remove(new BepInEx.Configuration.ConfigDefinition(key.Item1, key.Item2))) n++;
                if (n > 0) Config.Save();
            }
            catch (System.Exception e) { Log.LogWarning($"Old settings: {e.Message}"); }
        }
    }
}
