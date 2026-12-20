using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Every player's own house in the host's world. The game has one "home" yard and one set of house maps; in a
    /// multiplayer world each player gets their own copy of them, told apart by a map id:
    ///   - "Houses far apart": the yard and the house ("home", "myhouse", "myhousebuild") are per player.
    ///   - "Houses side by side": one shared yard; the house maps ("myhouse", "myhousebuild") are per player.
    /// The host's own copy keeps the plain scene name (its saves stay exactly as they were); anyone else's is
    /// "scene@steamId". Every shared thing (placed objects, chests, ground items, cut trees, monsters, who controls the
    /// map, who you see) uses <see cref="Current"/> instead of the scene name, so the copies never mix.
    /// Whose copy you are in: your own, unless you went to someone else's (portal / map / /home); walking between their
    /// yard and their house keeps you in theirs.
    /// </summary>
    internal static class HomeMaps
    {
        private static readonly HashSet<string> FarScenes = new HashSet<string> { "home", "myhouse", "myhousebuild" };
        private static readonly HashSet<string> NearScenes = new HashSet<string> { "myhouse", "myhousebuild" };
        /// <summary>Maps everyone has their own copy of, whichever house layout: My Field (the Magnate's warp skill).</summary>
        private static readonly HashSet<string> SoloScenes = new HashSet<string> { "skillfield" };
        /// <summary>
        /// Maps everyone has their own copy of, entered through someone's person: Chef J's palm garden. Through another
        /// player's Chef J you go into their garden (see <see cref="QuestPeople"/>), else into your own.
        /// </summary>
        private static readonly HashSet<string> GuideScenes = new HashSet<string> { "woodpalm" };
        private const string LobbyKey = "house_near";

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;
        private static ulong Host => S != null ? S.HostId.m_SteamID : 0;

        /// <summary>Owner of the house copy we are in / going to (0 = our own).</summary>
        private static ulong _owner;
        private static ulong _pending;
        private static string _lobbyValue;

        /// <summary>This world's house layout (the host's setting; friends read it from the lobby).</summary>
        internal static bool HouseNear
        {
            get
            {
                var s = S;
                if (s == null || !s.InLobby) return true;
                if (s.IsHost) return MpWorlds.CurrentWorld == null || MpWorlds.CurrentWorld.HouseNear;
                return SteamMatchmaking.GetLobbyData(s.Lobby, LobbyKey) != "0";
            }
        }

        internal static bool IsHouseScene(string scene)
        {
            var s = S;
            if (s == null || !s.InLobby || string.IsNullOrEmpty(scene) || !CoopFlow.InSharedSession) return false;
            return SoloScenes.Contains(scene) || (GuideScenes.Contains(scene) && SpouseShare.Copies) || (HouseNear ? NearScenes : FarScenes).Contains(scene);
        }

        /// <summary>Whose house copy we are in (only meaningful in a house map).</summary>
        internal static ulong Owner => _owner != 0 ? _owner : Me;

        internal static string MapIdOf(string scene)
        {
            if (!IsHouseScene(scene)) return scene;
            ulong o = Owner;
            return o == 0 || o == Host ? scene : scene + "@" + o;
        }

        /// <summary>The map we are in, as every shared system names it.</summary>
        internal static string Current => MapIdOf(SceneManager.GetActiveScene().name);

        /// <summary>We stand in a house map that is not our own (the game must not save that map into our save).</summary>
        internal static bool InOthersHouse => IsHouseScene(SceneManager.GetActiveScene().name) && Owner != Me;

        /// <summary>A map id back into the scene to load and whose copy it is.</summary>
        internal static string SceneOf(string mapId, out ulong owner)
        {
            owner = 0;
            int at = mapId != null ? mapId.IndexOf('@') : -1;
            if (at < 0) return mapId;
            ulong.TryParse(mapId.Substring(at + 1), out owner);
            return mapId.Substring(0, at);
        }

        /// <summary>Before loading the map a player is in (map id): returns the scene; their house copy is the one loaded.</summary>
        internal static string PrepareLoad(string mapId)
        {
            string scene = SceneOf(mapId, out ulong owner);
            if (IsHouseScene(scene)) SetNextOwner(owner == 0 ? Host : owner);
            return scene;
        }

        /// <summary>The next map load goes into <paramref name="owner"/>'s copy (if it is a house map).</summary>
        internal static void SetNextOwner(ulong owner) => _pending = owner == 0 ? Me : owner;

        /// <summary>Go to a player's house (yard when houses are far apart, the house itself when side by side).</summary>
        internal static bool VisitHouse(ulong owner, out string error)
        {
            error = null;
            if (!CoopFlow.InSharedSession || Santhai.playerManager == null) { error = Lang.T("ต้องอยู่ในโลกของ host ก่อน", "Enter the host's world first"); return false; }
            string scene = HouseNear ? "myhouse" : "home";
            SetNextOwner(owner);
            Santhai.playerManager.ChangeScene(scene, 0f, "");
            Plugin.Log.LogInfo($"Going to {(owner == Me ? "our own" : S.NameOf(new CSteamID(owner)) + "'s")} house ({MapIdOfOwner(scene, owner)}).");
            return true;
        }

        private static string MapIdOfOwner(string scene, ulong owner) => owner == 0 || owner == Host ? scene : scene + "@" + owner;

        /// <summary>A map load starts: whose copy will it be?</summary>
        private static void OnChangeScene(string enter)
        {
            // Just came back from dying and already going out (a door): the game would keep putting us at the bed's
            // spot for a few seconds - also in the next map (we came out somewhere wrong, then got moved to the door).
            var pm = Santhai.playerManager;
            if (pm != null && pm.SleepRespawn && Time.unscaledTime - SleepSync.RespawnedAt > 1f && Time.unscaledTime - SleepSync.RespawnedAt < 10f && CoopFlow.InSharedSession)
            {
                pm.SleepRespawn = false;
                Plugin.Log.LogInfo("Leaving the house right after coming back: not held at the bed any more.");
            }
            string from = SceneManager.GetActiveScene().name;
            ulong was = Owner;
            if (_pending != 0) { _owner = _pending == Me ? 0 : _pending; _pending = 0; }
            else if (SoloScenes.Contains(enter)) _owner = 0; // the My Field skill: always into our own field
            else if (!(IsHouseScene(from) && IsHouseScene(enter))) _owner = 0; // left the house maps: back to our own next time
            if (IsHouseScene(enter) || was != Owner)
                Plugin.Log.LogInfo($"Entering {MapIdOf(enter)}" + (Owner != Me ? $" ({S?.NameOf(new CSteamID(Owner))}'s {(GuideScenes.Contains(enter) ? "garden" : "house")})" : ""));
        }

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _owner = 0; _pending = 0; _lobbyValue = null; return; }
            if (s.IsHost && s.Lobby.IsValid())
            {
                string v = HouseNear ? "1" : "0";
                if (v != _lobbyValue) { _lobbyValue = v; SteamMatchmaking.SetLobbyData(s.Lobby, LobbyKey, v); }
            }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.ChangeScene))]
            private static void BeforeChangeScene(string enterScene)
            {
                try { OnChangeScene(enterScene); } catch (System.Exception e) { Plugin.Log.LogWarning($"House maps: {e.Message}"); }
            }

            // ---- placed things: stamped with / loaded for the house copy's id

            private static string _realScene;

            private static void UseMapId()
            {
                var sl = Santhai.sceneLoader;
                if (sl == null) return;
                string id = MapIdOf(sl.SceneLoaded);
                if (id == sl.SceneLoaded) return;
                _realScene = sl.SceneLoaded;
                sl.SceneLoaded = id;
            }

            private static void Restore()
            {
                if (_realScene == null || Santhai.sceneLoader == null) return;
                Santhai.sceneLoader.SceneLoaded = _realScene;
                _realScene = null;
            }

            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.CreateObject))]
            private static void BeforeCreate() => UseMapId();

            [HarmonyFinalizer, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.CreateObject))]
            private static void AfterCreate() => Restore();

            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlacedManager), "placingObject")]
            private static void BeforePlacing() => UseMapId();

            [HarmonyFinalizer, HarmonyPatch(typeof(ObjectPlacedManager), "placingObject")]
            private static void AfterPlacing() => Restore();

            /// <summary>Things in house copies never decay on save (like the game's own house maps).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.OnSavePlaced))]
            private static void BeforeSavePlaced(ObjectPlacedManager __instance)
            {
                foreach (var o in __instance.Objects)
                    if (o != null && o.Scene != null && o.Scene.IndexOf('@') > 0 && !__instance.IsOwnedScene.Contains(o.Scene))
                        __instance.IsOwnedScene.Add(o.Scene);
            }

            // ---- someone else's house: our game must not save that map into our own save, nor load ours into it

            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), "SaveItemOnScene")]
            private static bool BeforeSaveItems() => !InOthersHouse;

            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), nameof(GameSave.SaveOjbectsFertilizer))]
            private static bool BeforeSaveFertilizer() => !InOthersHouse;

            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), "SaveSceneNPC")]
            private static bool BeforeSaveNpc() => !InOthersHouse;

            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), nameof(GameSave.LoadOjbectsFertilizer))]
            private static bool BeforeLoadFertilizer(ref System.Collections.IEnumerator __result)
            {
                if (!InOthersHouse) return true;
                __result = Empty();
                return false;
            }

            private static System.Collections.IEnumerator Empty() { yield break; }
        }
    }
}
