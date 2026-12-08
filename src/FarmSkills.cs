using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Farmer / Magnate skills in a shared world:
    ///  - Magic Fertilizer: the crop speeds up on every machine (the one that grows it is the one that counts), and
    ///    everyone sees the fertilizer glow on it.
    ///  - The Magnate (daily money per crop): counts only the crops this player planted, not the friends' ones.
    ///  - Storm Ritual cast by a friend: rain only ever comes from the host, so the host's world starts raining.
    ///  - My Field: everyone has their own (see <see cref="HomeMaps.IsHouseScene"/>).
    /// </summary>
    internal static class FarmSkills
    {
        private static CoopSession S => CoopSession.Instance;

        // ------------------------------------------------------------------ Storm Ritual

        /// <summary>Set while our Storm Ritual starts (its rain call is ours to pass on to the host).</summary>
        internal static bool CastingRain;

        internal static void AskHostForRain(float seconds)
        {
            var s = S;
            if (s == null || !s.InLobby || s.IsHost) return;
            using var w = Protocol.BeginOwned(MsgType.RainCall, s.Me.m_SteamID, out var ms);
            w.Write(seconds);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"Storm Ritual: asked the host for {seconds:0} s of rain.");
        }

        private static void HostRain(ulong from, float seconds)
        {
            var world = Santhai.world;
            var s = S;
            if (world == null || s == null || !s.IsHost) return;
            seconds = Mathf.Clamp(seconds, 1f, 600f);
            var tr = Traverse.Create(world);
            if (world.IsRaining)
            {
                // Already raining: lasts at least as long as the ritual asks.
                float left = tr.Field<float>("RainDurationDay").Value - tr.Field<float>("timeRainCounter").Value;
                if (left < seconds) tr.Field<float>("RainDurationDay").Value = tr.Field<float>("timeRainCounter").Value + seconds;
            }
            else if (Santhai.SceneConfig != null && Santhai.SceneConfig.CanRain) world.StartRain(seconds, randomTime: false);
            else
            {
                // We are indoors (no rain in this map): the world rains all the same, like the game's own rain days.
                world.IsRaining = true;
                tr.Field<float>("RainDurationDay").Value = seconds;
                tr.Field<float>("timeRainCounter").Value = 0f;
                try { Santhai.save.ChangeObjectDataSaveByTAG("plant", 1, "100"); Santhai.save.ChangeObjectDataSaveByTAG("waterstorage", 0, "10000"); } catch { }
            }
            Plugin.Log.LogInfo($"Storm Ritual by {s.NameOf(new Steamworks.CSteamID(from))}: raining for {seconds:0} s.");
        }

        // ------------------------------------------------------------------ Magic Fertilizer

        private static bool _applying;

        private static void Fertilized(CanReceiveFertilizer f)
        {
            var s = S;
            if (_applying || f == null || s == null || !CoopFlow.InSharedWorld || s.Peers.Count == 0) return;
            var p = f.transform.position;
            using var w = Protocol.BeginOwned(MsgType.FertGive, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(p.x); w.Write(p.y);
            w.Write(f.PointValue); w.Write(f.TimeSet); w.Write(f.Duration);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"Magic Fertilizer on {f.name}: sent to the others.");
        }

        private static void ApplyFert(string map, Vector2 at, float value, long set, float duration)
        {
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || map != HomeMaps.Current) return;
            CanReceiveFertilizer best = null; float bestD = 0.6f;
            foreach (var f in Object.FindObjectsOfType<CanReceiveFertilizer>())
            {
                float d = Vector2.Distance(f.transform.position, at);
                if (d < bestD) { bestD = d; best = f; }
            }
            if (best == null) { Plugin.Log.LogInfo($"Magic Fertilizer from a friend: no crop at {at} here."); return; }
            _applying = true;
            try
            {
                best.Enabled = true;
                best.PointValue = value;
                best.TimeSet = set;
                best.Duration = duration;
                best.ApplyFartilizer();
            }
            finally { _applying = false; }
        }

        // ------------------------------------------------------------------ messages

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if ((MsgType)data[0] == MsgType.RainCall) { HostRain(owner, r.ReadSingle()); return; }
                string map = r.ReadString();
                var at = new Vector2(r.ReadSingle(), r.ReadSingle());
                float value = r.ReadSingle(); long set = r.ReadInt64(); float duration = r.ReadSingle();
                ApplyFert(map, at, value, set, duration);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Farm skill: {e.Message}"); }
        }

        // ------------------------------------------------------------------ The Magnate

        /// <summary>Whether a placed crop counts as ours for the daily money.</summary>
        private static bool Ours(ObjectPlacedSaved o)
        {
            ulong owner = CropOwners.OwnerOf(o.Key);
            ulong me = CropOwners.Me;
            if (owner != 0) return owner == me;
            // Planted before anyone was told who planted it: whoever owns that map's copy (the host for shared maps).
            string scene = o.Scene ?? "";
            int at = scene.IndexOf('@');
            if (at > 0) return ulong.TryParse(scene.Substring(at + 1), out var o2) && o2 == me;
            return S != null && S.IsHost;
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(FarmRainCall), "Start")]
            private static void BeforeRitual() => CastingRain = true;

            [HarmonyFinalizer, HarmonyPatch(typeof(FarmRainCall), "Start")]
            private static void AfterRitual() => CastingRain = false;

            [HarmonyPostfix, HarmonyPatch(typeof(CanReceiveFertilizer), nameof(CanReceiveFertilizer.Receiving))]
            private static void AfterReceiving(CanReceiveFertilizer __instance)
            {
                try { Fertilized(__instance); } catch (System.Exception e) { Plugin.Log.LogWarning($"Magic Fertilizer: {e.Message}"); }
            }

            /// <summary>The Magnate's daily money: only our own crops in the list while it counts.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.OnNextDay))]
            private static void BeforeNextDay(out List<ObjectPlacedSaved> __state)
            {
                __state = null;
                try
                {
                    var om = Santhai.objectManager;
                    if (!CoopFlow.InSharedWorld || om == null || om.Objects == null) return;
                    var mine = new List<ObjectPlacedSaved>();
                    foreach (var o in om.Objects) if (o != null && (o.ItemKey == null || !o.ItemKey.Contains("SEED") || Ours(o))) mine.Add(o);
                    if (mine.Count == om.Objects.Count) return;
                    __state = om.Objects;
                    om.Objects = mine;
                    Plugin.Log.LogInfo($"The Magnate: counting our own crops only ({__state.Count - mine.Count} of the others' left out).");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"The Magnate: {e.Message}"); }
            }

            [HarmonyFinalizer, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.OnNextDay))]
            private static void AfterNextDay(List<ObjectPlacedSaved> __state)
            {
                if (__state != null && Santhai.objectManager != null) Santhai.objectManager.Objects = __state;
            }
        }
    }
}
