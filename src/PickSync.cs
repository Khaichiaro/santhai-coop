using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Things you pick by hand in any map (mushrooms, flowers, fruit, herbs: the game's ResourceHavest): picked for
    /// everyone, and they grow back at the same moment for everyone (the shared game clock).
    /// The game keeps "how many are left / when it last grew" only on the object while the map is loaded; here every
    /// player keeps that for every map: whoever picks one tells the others (also those in other maps), the host gives a
    /// newcomer the whole list, and a map that loads takes it over (with the growing back done since).
    /// Monster corpses (also ResourceHavest) are not these: see <see cref="CorpseSync"/>.
    /// </summary>
    internal static class PickSync
    {
        private class St { public int Res; public long T; public bool Raw; public long RawT; }

        private static readonly Dictionary<string, Dictionary<string, St>> _maps = new Dictionary<string, Dictionary<string, St>>();
        private static readonly AccessTools.FieldRef<ResourceHavest, long> TimeTmp = AccessTools.FieldRefAccess<ResourceHavest, long>("timeTmp");

        private static CoopSession S => CoopSession.Instance;
        private static long Now => Santhai.timer != null ? Santhai.timer.GameTime : 0;
        private static bool _applying;

        private static string KeyOf(ResourceHavest h)
        {
            var p = h.transform.position;
            return h.name + "@" + Mathf.RoundToInt(p.x * 4f) + "," + Mathf.RoundToInt(p.y * 4f);
        }

        /// <summary>A pickable that belongs to the map (not a corpse that appeared later).</summary>
        private static bool IsMapPick(ResourceHavest h)
        {
            if (h == null || h.IsInfinity) return false;
            if (CorpseSync.IsCorpse(h)) return false;
            string n = h.transform.root.name;
            return !n.Contains("Dead") && !n.StartsWith("SanthaiCoop");
        }

        private static St StateOf(ResourceHavest h) =>
            new St { Res = h.Resource, T = TimeTmp(h), Raw = h.IsRaw, RawT = h.rawTimeTmp };

        // ------------------------------------------------------------------ ours

        private static void Picked(ResourceHavest h)
        {
            if (_applying || !CoopFlow.InSharedWorld || !IsMapPick(h)) return;
            string map = HomeMaps.Current, key = KeyOf(h);
            var st = StateOf(h);
            Remember(map, key, st);
            var s = S;
            if (s == null || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.PickState, s.Me.m_SteamID, out var ms);
            Write(w, map, key, st);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static void Write(BinaryWriter w, string map, string key, St st)
        {
            w.Write(map); w.Write(key); w.Write(st.Res); w.Write(st.T); w.Write(st.Raw); w.Write(st.RawT);
        }

        private static void Remember(string map, string key, St st)
        {
            if (!_maps.TryGetValue(map, out var m)) _maps[map] = m = new Dictionary<string, St>();
            m[key] = st;
        }

        // ------------------------------------------------------------------ theirs

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if ((MsgType)data[0] == MsgType.PickFull)
                {
                    int n = r.ReadInt32();
                    for (int i = 0; i < n; i++) ReadOne(r);
                    _appliedScene = -1; // the map we're in takes it over now
                    return;
                }
                ReadOne(r);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Picked things: {e.Message}"); }
        }

        private static void ReadOne(BinaryReader r)
        {
            string map = r.ReadString(), key = r.ReadString();
            var st = new St { Res = r.ReadInt32(), T = r.ReadInt64(), Raw = r.ReadBoolean(), RawT = r.ReadInt64() };
            Remember(map, key, st);
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || map != HomeMaps.Current) return;
            foreach (var h in Object.FindObjectsOfType<ResourceHavest>())
                if (IsMapPick(h) && KeyOf(h) == key) { Apply(h, st); break; }
        }

        /// <summary>Host -> a friend who just connected (or everyone): every map's picked things.</summary>
        internal static void SendFull(Steamworks.CSteamID? to = null)
        {
            var s = S;
            if (s == null || !s.IsHost) return;
            int count = 0;
            foreach (var m in _maps.Values) count += m.Count;
            if (count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.PickFull, s.Me.m_SteamID, out var ms);
            w.Write(count);
            foreach (var m in _maps) foreach (var kv in m.Value) Write(w, m.Key, kv.Key, kv.Value);
            w.Flush();
            var data = ms.ToArray();
            if (to.HasValue) SteamTransport.Send(to.Value, data, data.Length, reliable: true);
            else s.SendOwned(data, reliable: true);
        }

        /// <summary>Put the shared state on the game's object, with what grew back since (by the shared clock).</summary>
        private static void Apply(ResourceHavest h, St st)
        {
            int res = st.Res; long t = st.T;
            if (h.ReGrowTime > 0f && res < h.ResourceMax)
            {
                long steps = (long)((Now - t) / h.ReGrowTime);
                if (steps > 0)
                {
                    res = (int)Mathf.Min(h.ResourceMax, res + steps);
                    t += (long)(steps * h.ReGrowTime);
                    if (res >= h.ResourceMax) t = Now;
                }
            }
            _applying = true;
            try
            {
                h.Resource = res;
                TimeTmp(h) = t;
                h.IsRaw = st.Raw;
                h.rawTimeTmp = st.RawT;
                h.Visible(h.Resource);
                if (h.PickedObj != null) h.PickedObj.SetActive(h.Resource > 0);
            }
            finally { _applying = false; }
        }

        private static int _appliedScene = -1;

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _maps.Clear(); _appliedScene = -1; return; }
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || Time.timeSinceLevelLoad < 0.3f) return;
            var scene = SceneManager.GetActiveScene();
            if (scene.handle == _appliedScene) return;
            _appliedScene = scene.handle;
            if (!_maps.TryGetValue(HomeMaps.Current, out var m) || m.Count == 0) return;
            int n = 0;
            foreach (var h in Object.FindObjectsOfType<ResourceHavest>())
            {
                if (!IsMapPick(h) || !m.TryGetValue(KeyOf(h), out var st)) continue;
                Apply(h, st);
                n++;
            }
            if (n > 0) Plugin.Log.LogInfo($"Picked things in {HomeMaps.Current}: {n} as the others left them.");
        }

        [HarmonyPatch]
        private static class Patches
        {
            private static void Before(ResourceHavest __instance, out int __state) => __state = __instance != null ? __instance.Resource : 0;

            [HarmonyPrefix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.Havesting))]
            private static void B1(ResourceHavest __instance, out int __state) => Before(__instance, out __state);

            [HarmonyPostfix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.Havesting))]
            private static void A1(ResourceHavest __instance, int __state)
            {
                try { if (__instance != null && __instance.Resource != __state) Picked(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Picked thing: {e.Message}"); }
            }

            /// <summary>Villagers pick too: from the machine that runs them.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.AIHavesting))]
            private static void B2(ResourceHavest __instance, out int __state) => Before(__instance, out __state);

            [HarmonyPostfix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.AIHavesting))]
            private static void A2(ResourceHavest __instance, int __state)
            {
                try { if (__instance != null && __instance.Resource != __state && !MonsterSync.PuppetMode) Picked(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Picked thing (villager): {e.Message}"); }
            }
        }
    }
}
