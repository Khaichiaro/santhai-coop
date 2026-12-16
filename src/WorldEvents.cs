using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Things in the maps that the game shows or hides by a player's story progress (a raft at the dock once it is
    /// built, a repaired bridge...: the game's ShowIfEvented / ShowWhenEventPassed). In the host's world they follow
    /// the host's progress, so everyone sees the same map: the host sends its list of events, a friend's game uses it
    /// for these (their own progress still counts for their own quests and dialogs).
    /// </summary>
    internal static class WorldEvents
    {
        private static readonly HashSet<string> _host = new HashSet<string>();
        private static bool _have;
        private static int _sentCount = -1;
        private static float _nextSend;

        private static CoopSession S => CoopSession.Instance;

        /// <summary>Friend in the host's world: does the host have this event?</summary>
        private static bool UseHost => _have && S != null && S.InLobby && !S.IsHost && CoopFlow.InSharedWorld;

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _have = false; _host.Clear(); _sentCount = -1; return; }
            if (!s.IsHost || s.Peers.Count == 0 || Time.unscaledTime < _nextSend) return;
            var pm = Santhai.playerManager;
            if (pm == null || pm.Evented == null) return;
            // on change, and now and then for whoever joined since
            if (pm.Evented.Count == _sentCount && Time.unscaledTime < _nextSend + 20f) { _nextSend = Time.unscaledTime + 2f; return; }
            _nextSend = Time.unscaledTime + 2f;
            _sentCount = pm.Evented.Count;
            using var w = Protocol.BeginOwned(MsgType.HostEvents, s.Me.m_SteamID, out var ms);
            w.Write(pm.Evented.Count);
            foreach (var e in pm.Evented) w.Write(e ?? "");
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                var s = S;
                if (s == null || owner != s.HostId.m_SteamID) return;
                using var r = Protocol.OpenPayload(data);
                int n = r.ReadInt32();
                _host.Clear();
                for (int i = 0; i < n; i++) _host.Add(r.ReadString());
                if (!_have) Plugin.Log.LogInfo($"The host's story progress: {n} event(s) (map things like the raft follow it).");
                _have = true;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Host events: {e.Message}"); }
        }

        /// <summary>Set while one of those map things checks: the host's events stand in for ours.</summary>
        private static int _checking;

        [HarmonyPatch]
        private static class Patches
        {
            private static void Begin(out bool __state) { __state = UseHost; if (__state) _checking++; }
            private static void End(bool __state) { if (__state && _checking > 0) _checking--; }

            [HarmonyPrefix, HarmonyPatch(typeof(ShowIfEvented), "Update")] private static void B1(out bool __state) => Begin(out __state);
            [HarmonyFinalizer, HarmonyPatch(typeof(ShowIfEvented), "Update")] private static void E1(bool __state) => End(__state);
            [HarmonyPrefix, HarmonyPatch(typeof(ShowWhenEventPassed), nameof(ShowWhenEventPassed.OnUpdate))] private static void B2(out bool __state) => Begin(out __state);
            [HarmonyFinalizer, HarmonyPatch(typeof(ShowWhenEventPassed), nameof(ShowWhenEventPassed.OnUpdate))] private static void E2(bool __state) => End(__state);

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.IsEvented))]
            private static bool BeforeIsEvented(string key, ref bool __result)
            {
                if (_checking == 0) return true;
                __result = !string.IsNullOrEmpty(key) && _host.Contains(key);
                return false;
            }

            /// <summary>
            /// An NPC's saved data piece that never started (a copy of another player's helper / pet / follower here):
            /// it has no save key, and the game's save of the map's NPCs stopped at it (warps waited for that save).
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCSaveData), nameof(NPCSaveData.SaveData))]
            private static bool BeforeNpcSave(NPCSaveData __instance)
            {
                if (__instance == null) return false;
                if (string.IsNullOrEmpty(NpcSaveKey(__instance))) return false;
                var root = __instance.transform.root;
                return root.GetComponent<LiveTarget>() == null && root.GetComponent<StayCopy>() == null && !root.name.StartsWith("SanthaiCoop");
            }
        }

        private static readonly AccessTools.FieldRef<NPCSaveData, string> NpcSaveKey = AccessTools.FieldRefAccess<NPCSaveData, string>("key");
    }
}
