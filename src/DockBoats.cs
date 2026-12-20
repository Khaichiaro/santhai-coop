using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The raft (Fisher's "Rafter" skill) and the boat (Captain) at the fishing spots: the game shows them only when the
    /// player on that machine has the skill. In the host's world they show on everyone's screen when anyone in the map
    /// has it (the boat wins over the raft, as in the game). Free fish on the raft stays the skill owner's own.
    /// </summary>
    internal static class DockBoats
    {
        private const byte Raft = 1, Boat = 2;
        private static readonly Dictionary<ulong, byte> _flags = new Dictionary<ulong, byte>();
        private static readonly List<(ulong id, float at)> _here = new List<(ulong, float)>();
        private static readonly HashSet<int> _shownByUs = new HashSet<int>();
        private static byte _own, _sent = 255, _hereFlags;
        private static float _nextSend, _nextLook;

        private static CoopSession S => CoopSession.Instance;

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _flags.Clear(); _sent = 255; _hereFlags = 0; return; }
            var inv = Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.Inventory : null;
            if (inv != null && Santhai.IsInventoryLoaded)
                _own = (byte)((inv.GetSkillCollector("S_FISH8") != null ? Raft : 0) | (inv.GetSkillCollector("CAPTAIN_1") != null ? Boat : 0));
            // who is here with which skill
            byte here = 0;
            if (CoopFlow.InSharedWorld && PlayerSync.Instance != null)
            {
                _here.Clear();
                PlayerSync.Instance.OthersInScene(HomeMaps.Current, _here);
                foreach (var (id, _) in _here) if (_flags.TryGetValue(id, out var f)) here |= f;
            }
            _hereFlags = here;
            if (s.Peers.Count == 0) return;
            if (_own == _sent && Time.unscaledTime < _nextSend) return;
            _sent = _own;
            _nextSend = Time.unscaledTime + 5f;
            using var w = Protocol.BeginOwned(MsgType.DockSkills, s.Me.m_SteamID, out var ms);
            w.Write(_own);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                byte f = r.ReadByte();
                if (!_flags.TryGetValue(owner, out var was) || was != f)
                    Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))}: dock skills {(f == 0 ? "none" : ((f & Raft) != 0 ? "raft " : "") + ((f & Boat) != 0 ? "boat" : ""))} (shown at the fishing spots when they are there).");
                _flags[owner] = f;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Dock skills: {e.Message}"); }
        }

        [HarmonyPatch(typeof(CaptainSkill1_Active), "LateUpdate")]
        private static class Patch
        {
            private static void Prefix(CaptainSkill1_Active __instance)
            {
                var s = S;
                if (__instance == null || s == null || !s.InLobby || !CoopFlow.InSharedWorld) return;
                byte all = (byte)(_own | _hereFlags);
                bool raft = (all & Raft) != 0, boat = (all & Boat) != 0;
                __instance.raft_S = raft;
                __instance.boat_S = boat;
                int id = __instance.GetInstanceID();
                if (raft || boat) { if ((_hereFlags & ~_own) != 0) _shownByUs.Add(id); return; }
                // nobody here has it any more: take away what we put up (never what the map shows on its own)
                if (!_shownByUs.Remove(id)) return;
                if (__instance.RaftObject != null) __instance.RaftObject.SetActive(false);
                if (__instance.BoatObject != null) __instance.BoatObject.SetActive(false);
            }
        }
    }
}
