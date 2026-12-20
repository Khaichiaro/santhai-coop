using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// What a player does to monsters run by another machine, besides damage:
    ///  - hiding (Aspect of Cat, Phantom Walk): the game's monsters skip a hidden target; our stand-in on the map's
    ///    controller is hidden too while we are;
    ///  - stun and push-lock on a monster copy: done to the real monster on the controller;
    ///  - monster arrows: the controller's arrows are followed live; copies never shoot their own;
    ///  - the Businessman's balloon waiting where its owner warped to: shown to the others in that map.
    /// </summary>
    internal static class CombatSync
    {
        private static CoopSession S => CoopSession.Instance;

        // ------------------------------------------------------------------ hiding

        private static bool _sentHidden;
        private static float _nextHide;
        private static readonly Dictionary<ulong, bool> _hidden = new Dictionary<ulong, bool>();

        internal static bool IsHidden(ulong id) => _hidden.TryGetValue(id, out var h) && h;

        private static void TickHide()
        {
            var s = S;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (s == null || p == null || !CoopFlow.InSharedWorld) return;
            bool hidden = p.IsWildWalked;
            // on change, and again now and then (for whoever came into the map / took it over since)
            if (hidden == _sentHidden && Time.unscaledTime < _nextHide) return;
            _sentHidden = hidden;
            _nextHide = Time.unscaledTime + 2f;
            if (s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.PlayerHide, s.Me.m_SteamID, out var ms);
            w.Write(hidden);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveHide(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                bool h = r.ReadBoolean();
                if (IsHidden(owner) != h) Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))} is {(h ? "hidden from" : "seen by")} the monsters.");
                _hidden[owner] = h;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Hide: {e.Message}"); }
        }

        // ------------------------------------------------------------------ stun / push on a copy

        private const byte Stun = 0, PushLock = 1;

        private static void SendToController(MonsterPuppet p, byte what, float time)
        {
            var s = S;
            if (s == null || p == null || !MonsterSync.PuppetMode) return;
            using var w = Protocol.BeginOwned(MsgType.MonsterStun, s.Me.m_SteamID, out var ms);
            w.Write(MonsterSync.MapController); w.Write(HomeMaps.Current); w.Write(p.NetId); w.Write(what); w.Write(time);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveStun(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                ulong controller = r.ReadUInt64(); string map = r.ReadString(); int netId = r.ReadInt32(); byte what = r.ReadByte(); float time = r.ReadSingle();
                if (S == null || controller != S.Me.m_SteamID || map != HomeMaps.Current) return;
                var npc = MonsterSync.Instance != null ? MonsterSync.Instance.ControlledNpc(netId) : null;
                if (npc == null || !npc.IsAlive) return;
                _applying = true;
                try
                {
                    if (what == Stun) npc.Stunned(time);
                    else npc.ApplyPush(time);
                }
                finally { _applying = false; }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Stun: {e.Message}"); }
        }

        private static bool _applying;

        // ------------------------------------------------------------------ the balloon at the warp's end

        private static bool _showingBalloon;

        private static void BalloonShown()
        {
            var s = S;
            if (_showingBalloon || s == null || s.Peers.Count == 0 || !CoopFlow.InSharedWorld) return;
            using var w = Protocol.BeginOwned(MsgType.BalloonHere, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo("My Ballon: waiting here, shown to the others.");
        }

        private static readonly Dictionary<string, float> _balloonAt = new Dictionary<string, float>();

        internal static void ReceiveBalloon(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string map = r.ReadString();
                _balloonAt[map] = Time.unscaledTime + 120f; // also for whoever comes in a bit later
                if (map == HomeMaps.Current) ShowBalloon();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Balloon: {e.Message}"); }
        }

        private static void ShowBalloon()
        {
            var cfg = Santhai.SceneConfig;
            if (cfg == null || cfg.BallonSkill == null || cfg.BallonSkill.activeSelf) return;
            _showingBalloon = true;
            try { cfg.ShowBallonSkill(); } finally { _showingBalloon = false; }
        }

        private static int _balloonScene = -1;

        private static void TickBalloon()
        {
            if (_balloonAt.Count == 0 || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            int h = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (h == _balloonScene) return;
            _balloonScene = h;
            if (_balloonAt.TryGetValue(HomeMaps.Current, out var until) && Time.unscaledTime < until) ShowBalloon();
        }

        // ------------------------------------------------------------------ monster arrows

        /// <summary>Set while the controller's monster shoots: what it makes is followed live on the others' screens.</summary>
        internal static int MonsterShooting;

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _hidden.Clear(); _balloonAt.Clear(); return; }
            TickHide();
            TickBalloon();
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.Stunned))]
            private static void BeforeStun(CharacterSystem __instance, float time)
            {
                if (_applying || __instance == null) return;
                var p = __instance.GetComponent<MonsterPuppet>();
                if (p != null) try { SendToController(p, Stun, time); } catch { }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.ApplyPush))]
            private static void BeforePush(CharacterSystem __instance, float time)
            {
                if (_applying || __instance == null) return;
                var p = __instance.GetComponent<MonsterPuppet>();
                if (p != null) try { SendToController(p, PushLock, time); } catch { }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(LevelConfig), nameof(LevelConfig.ShowBallonSkill))]
            private static void AfterBalloon() { try { BalloonShown(); } catch { } }

            /// <summary>A monster copy never shoots (its arrows would be its own); the controller's ones are followed.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), "throwObject")]
            private static bool BeforeShoot(NPCCharacter __instance, out bool __state)
            {
                __state = false;
                if (__instance == null || !CoopFlow.InSharedWorld) return true;
                if (__instance.GetComponent<MonsterPuppet>() != null) return false;
                if (MonsterSync.Instance != null && MonsterSync.Instance.NetIdOf(__instance) != 0) { MonsterShooting++; __state = true; }
                return true;
            }

            [HarmonyFinalizer, HarmonyPatch(typeof(NPCCharacter), "throwObject")]
            private static void AfterShoot(bool __state) { if (__state && MonsterShooting > 0) MonsterShooting--; }
        }
    }
}
