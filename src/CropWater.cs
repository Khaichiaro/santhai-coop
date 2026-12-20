using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// How long a watered crop takes to dry, chosen per multiplayer world when it is made: from "as the game does it"
    /// up to one game day. The game dries a crop a little on every update while its map is loaded (alone you mostly
    /// leave the map, so it lasts; together someone is nearly always there, so it dried within minutes). With a
    /// setting of N hours the water still goes down bit by bit, but never faster than evenly over N game hours since
    /// the last watering (or rain). The game's own drying stays the fastest; it can only be slower.
    /// The time of the last watering travels with the crop's data (an extra field after the game's six), so every
    /// machine and the host's saved list agree on it.
    /// </summary>
    internal static class CropWater
    {
        private const string LobbyKey = "water_hours";
        private static readonly int[] Choices = { 0, 6, 12, 18, 24 };

        private static readonly Dictionary<int, long> _wateredAt = new Dictionary<int, long>();
        private static long Now => Santhai.timer != null ? Santhai.timer.GameTime : 0;
        private static float Day => Santhai.timer != null && Santhai.timer.SecPerDay > 0f ? Santhai.timer.SecPerDay : 0f;
        private static string _published;

        internal static string HoursText(int h) => h <= 0 ? Lang.T("ตามเกม", "game default") : h >= 24 ? Lang.T("1 วัน", "1 day") : h + Lang.T(" ชม.", " h");

        internal static int NextHours(int h)
        {
            for (int i = 0; i < Choices.Length; i++) if (Choices[i] > h) return Choices[i];
            return Choices[0];
        }

        /// <summary>This world's setting: the host's world record; friends read it from the lobby.</summary>
        internal static int WorldHours
        {
            get
            {
                var s = CoopSession.Instance;
                if (s == null || !s.InLobby) return 0;
                if (s.IsHost) return MpWorlds.CurrentWorld != null ? Mathf.Clamp(MpWorlds.CurrentWorld.WaterHours, 0, 24) : 0;
                return int.TryParse(SteamMatchmaking.GetLobbyData(s.Lobby, LobbyKey), out int h) ? Mathf.Clamp(h, 0, 24) : 0;
            }
        }

        /// <summary>Host: tells the friends this world's setting.</summary>
        internal static void Tick()
        {
            var s = CoopSession.Instance;
            if (s == null || !s.IsHost || !s.Lobby.IsValid()) { _published = null; return; }
            string v = WorldHours.ToString();
            if (v == _published) return;
            _published = v;
            SteamMatchmaking.SetLobbyData(s.Lobby, LobbyKey, v);
            Plugin.Log.LogInfo($"Crops in this world stay wet: {HoursText(WorldHours)}.");
        }

        internal static void SetWatered(Plant p, long when)
        {
            if (p == null || when <= 0) return;
            int id = p.GetInstanceID();
            if (_wateredAt.TryGetValue(id, out var was) && was >= when) return;
            _wateredAt[id] = when;
        }

        internal static long WateredAt(Plant p) => p != null && _wateredAt.TryGetValue(p.GetInstanceID(), out var t) ? t : 0;

        /// <summary>The least water the crop may have now: evenly down from full over the world's hours.</summary>
        private static void KeepUp(Plant p)
        {
            int hours = WorldHours;
            long t = WateredAt(p);
            if (hours <= 0 || t <= 0 || Day <= 0f) return;
            float span = Day * hours / 24f;
            float left = 1f - (Now - t) / span;
            if (left <= 0f) return;
            float least = p.WaterMax * Mathf.Min(1f, left);
            if (p.Water < least) p.Water = least;
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>The game's six fields, plus when it was last watered.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(Plant), nameof(Plant.PrepareData))]
            private static bool BeforePrepare(Plant __instance)
            {
                if (!CoopFlow.InSharedSession || Santhai.timer == null) return true;
                var p = __instance;
                string value = p.GrowTime + "," + p.Water + "," + p.SpawnTime + "," + p.HealthPoint + "," + p.FruitCount + "," + Santhai.timer.GameTime + "," + WateredAt(p);
                p.gameObject.SendMessageUpwards("SaveData", value, SendMessageOptions.DontRequireReceiver);
                return false;
            }

            [HarmonyPostfix, HarmonyPatch(typeof(Plant), nameof(Plant.ApplyData))]
            private static void AfterApply(Plant __instance, string data)
            {
                try
                {
                    var f = string.IsNullOrEmpty(data) ? null : data.Split(',');
                    if (f != null && f.Length > 6 && long.TryParse(f[6], out var t)) SetWatered(__instance, t);
                    if (CoopFlow.InSharedSession) KeepUp(__instance);
                }
                catch { }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(Plant), nameof(Plant.Watering))]
            private static void AfterWatering(Plant __instance) => SetWatered(__instance, Now);

            /// <summary>After the game's drying: not below what the world's setting allows; rain counts as watering.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(Plant), "LifetimeUpdate", typeof(long))]
            private static void AfterLifetime(Plant __instance)
            {
                if (!CoopFlow.InSharedWorld || __instance == null) return;
                var w = Santhai.world;
                if (w != null && w.IsRaining && w.Atmosphere != null && w.Atmosphere.Sky != null) SetWatered(__instance, Now);
                KeepUp(__instance);
            }
        }
    }
}
