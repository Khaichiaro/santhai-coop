using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// One clock for everyone in the host's world (while friends are online):
    ///  - Nobody's game jumps the clock on its own (sleeping, dying and waking up at home, long map travel): the game's
    ///    time jumps are switched off, except for the shared sleep below.
    ///  - Going to bed puts you "in bed, waiting". When every player in the world is in bed, the host sleeps (the game's
    ///    own sleep: hours pass, everyone saves) and everyone's game sleeps with it.
    ///  - A bed someone is sleeping in is taken: nobody else can lie down in it. Walking away = out of bed.
    /// </summary>
    internal static class SleepSync
    {
        private class InBed { public string Scene; public Vector2 Pos; }

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>True while friends share our clock (time jumps of one player would move everyone's).</summary>
        internal static bool Shared => CoopFlow.InSharedWorld && S != null && S.InLobby && S.Peers.Count > 0;

        private static readonly Dictionary<ulong, InBed> _inBed = new Dictionary<ulong, InBed>();
        private static GameObject _myBed;
        private static bool _myBedOld; // SleepBed (true) or Sleep (false)
        private static Vector3 _myBedAt;
        private static string _myBedScene;
        private static float _nextHint;
        private static float _inBedSince;
        /// <summary>Set while the shared sleep runs: the game's own sleep (and its time jump) may go ahead.</summary>
        internal static bool Running;
        private static readonly HashSet<string> _blockedLogged = new HashSet<string>();

        // ------------------------------------------------------------------ time jumps

        internal static bool AllowTimeTravel(float amount)
        {
            if (!Shared || Running || amount == 0f) return true;
            string why = new System.Diagnostics.StackTrace().GetFrame(3)?.GetMethod()?.Name ?? "?";
            if (_blockedLogged.Add(why)) Plugin.Log.LogInfo($"Time jump of {amount:0}s ({why}) skipped: the clock is shared with the other players.");
            return false;
        }

        // ------------------------------------------------------------------ beds

        /// <summary>The game wants us to sleep in <paramref name="bed"/>: false = we wait for the others instead.</summary>
        internal static bool BeforeSleep(GameObject bed, bool sleepBed)
        {
            if (!Shared || Running) return true;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (p != null && p.Inventory != null && p.Inventory.EatPill) return true; // the space trip, not a real sleep
            if (bed == null) return true;
            string scene = HomeMaps.Current;
            foreach (var kv in _inBed)
                if (kv.Key != Me && kv.Value.Scene == scene && Vector2.Distance(kv.Value.Pos, bed.transform.position) < 1.5f)
                {
                    Say($"{S.NameOf(new CSteamID(kv.Key))} นอนเตียงนี้อยู่ - นอนไม่ได้");
                    return false;
                }
            _myBed = bed; _myBedOld = sleepBed; _myBedAt = bed.transform.position; _myBedScene = scene; _inBedSince = Time.unscaledTime;
            SetMine(true, scene, bed.transform.position);
            return false;
        }

        private static void SetMine(bool on, string scene, Vector2 pos)
        {
            if (on) _inBed[Me] = new InBed { Scene = scene, Pos = pos }; else _inBed.Remove(Me);
            using var w = Protocol.BeginOwned(MsgType.SleepState, Me, out var ms);
            w.Write(on); w.Write(scene ?? ""); w.Write(pos.x); w.Write(pos.y);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo(on ? "In bed: waiting for everyone to go to bed." : "Out of bed.");
            if (on) Say($"เข้านอนแล้ว รอทุกคนนอน ({Count()})");
            CheckAll();
        }

        private static string Count() => $"{_inBed.Count}/{Everyone().Count}";

        private static List<ulong> Everyone()
        {
            var list = new List<ulong> { Me };
            if (S != null) foreach (var m in S.Members) list.Add(m.m_SteamID);
            return list;
        }

        private static void Say(string text)
        {
            CoopChat.Instance?.System(text);
            if (Santhai.HUD != null && Santhai.HUD.ActionText != null && Santhai.gameData != null)
                Santhai.HUD.ActionText.AddActionText(text, Santhai.gameData.TimeIcon, "coopsleep", 3f, permanent: false);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if ((MsgType)data[0] == MsgType.SleepNow) { if (owner == S.HostId.m_SteamID) RunSleep(); return; }
                bool on = r.ReadBoolean();
                string scene = r.ReadString();
                var pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                if (on) _inBed[owner] = new InBed { Scene = scene, Pos = pos }; else _inBed.Remove(owner);
                string name = S.NameOf(new CSteamID(owner));
                Say(on ? $"{name} เข้านอนแล้ว ({Count()})" : $"{name} ลุกจากเตียง ({Count()})");
                CheckAll();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep sync: {e.Message}"); }
        }

        /// <summary>Host: everyone in bed? Then the night passes for everyone.</summary>
        private static void CheckAll()
        {
            if (S == null || !S.IsHost) return;
            foreach (var id in Everyone()) if (!_inBed.ContainsKey(id)) return;
            Plugin.Log.LogInfo("Everyone is in bed: sleeping now (everyone).");
            using var w = Protocol.BeginOwned(MsgType.SleepNow, Me, out var ms);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            RunSleep();
        }

        /// <summary>The game's own sleep, now that everyone is in bed.</summary>
        private static void RunSleep()
        {
            _inBed.Clear();
            var bed = _myBed;
            bool old = _myBedOld;
            _myBed = null;
            if (bed == null || Santhai.HUD == null) { Plugin.Log.LogInfo("The night passes (we were not in a bed here)."); return; }
            Running = true;
            try
            {
                if (old) Santhai.HUD.SleepBed(bed); else Santhai.HUD.Sleep(bed);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Shared sleep: {e.Message}"); }
            finally { Running = false; }
        }

        internal static void Tick()
        {
            if (S == null || !S.InLobby) { _inBed.Clear(); _myBed = null; return; }
            // Players who left are not waited for.
            List<ulong> gone = null;
            foreach (var id in _inBed.Keys) if (id != Me && !Everyone().Contains(id)) (gone ??= new List<ulong>()).Add(id);
            if (gone != null) { foreach (var id in gone) _inBed.Remove(id); CheckAll(); }
            if (_myBed == null && !_inBed.ContainsKey(Me)) return;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            float away = p != null ? Vector2.Distance(p.transform.position, _myBedAt) : 0f;
            // The game moves us when we lie down: only walking well away (after a moment) gets us out of bed.
            bool left = _myBed == null || p == null || HomeMaps.Current != _myBedScene ||
                        (Time.unscaledTime - _inBedSince > 2f && away > 3.5f);
            if (left)
            {
                Plugin.Log.LogInfo($"Out of bed: {(_myBed == null ? "bed gone" : p == null ? "no player" : HomeMaps.Current != _myBedScene ? "left the map" : $"walked {away:0.0} away")}.");
                _myBed = null; SetMine(false, _myBedScene, _myBedAt); return;
            }
            if (Time.unscaledTime >= _nextHint)
            {
                _nextHint = Time.unscaledTime + 4f;
                if (Santhai.HUD != null && Santhai.HUD.ActionText != null && Santhai.gameData != null)
                    Santhai.HUD.ActionText.AddActionText($"รอทุกคนเข้านอน ({Count()}) - เดินออกเพื่อลุก", Santhai.gameData.TimeIcon, "coopsleep", 4f, permanent: false);
            }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(GameTimer), nameof(GameTimer.TimeTravel))]
            private static bool BeforeTimeTravel(float time)
            {
                try { return AllowTimeTravel(time); } catch { return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.SleepBed))]
            private static bool BeforeSleepBed(GameObject bed)
            {
                try { return BeforeSleep(bed, true); } catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep: {e.Message}"); return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.Sleep))]
            private static bool BeforeSleepP(GameObject bed)
            {
                try { return BeforeSleep(bed, false); } catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep: {e.Message}"); return true; }
            }
        }
    }
}
