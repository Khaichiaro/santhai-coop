using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Shared items on the ground (only while in the host's world, same map):
    /// whoever drops an item (monster loot, a dropped stack, harvest) tells everyone, and a copy appears on their machine;
    /// whoever picks one up tells everyone, and it disappears for the others. Items are matched by the game's ItemUID.
    /// Copies are never saved into anyone's map save.
    /// </summary>
    internal static class GroundItemSync
    {
        /// <summary>True while we create a copy of someone else's item (so it isn't announced again).</summary>
        private static bool _applying;

        private static bool Active => CoopFlow.InSharedWorld && CoopSession.Instance != null && CoopSession.Instance.Peers.Count > 0;

        // ------------------------------------------------------------------ send

        internal static void AnnounceDrop(ItemDrop drop)
        {
            if (_applying || drop == null || drop.Item == null || !Active) return;
            if (string.IsNullOrEmpty(drop.ItemUID)) drop.ItemUID = Santhai.GetUniqueID();
            var s = CoopSession.Instance;
            using var w = Protocol.BeginOwned(MsgType.ItemSpawn, s.Me.m_SteamID, out var ms);
            w.Write(SceneManager.GetActiveScene().name);
            w.Write(drop.ItemUID);
            w.Write(drop.Item.ItemKey ?? "");
            w.Write(drop.Number);
            var p = drop.transform.position;
            w.Write(p.x); w.Write(p.y);
            w.Write(drop.LifeTime);
            w.Write(drop.AdditionData ?? "");
            w.Write(drop.UpgradedData ?? "");
            w.Write(drop.GemData ?? "");
            w.Write(drop.Data);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void AnnouncePickup(ItemDrop drop)
        {
            if (_applying || drop == null || string.IsNullOrEmpty(drop.ItemUID) || !Active) return;
            var s = CoopSession.Instance;
            using var w = Protocol.BeginOwned(MsgType.ItemTaken, s.Me.m_SteamID, out var ms);
            w.Write(SceneManager.GetActiveScene().name);
            w.Write(drop.ItemUID);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        // ------------------------------------------------------------------ receive

        internal static void Receive(ulong owner, byte[] data)
        {
            if (!CoopFlow.InSharedWorld) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString();
                if (scene != SceneManager.GetActiveScene().name) return;
                string uid = r.ReadString();
                if ((MsgType)data[0] == MsgType.ItemTaken) { RemoveLocal(uid); return; }

                string key = r.ReadString();
                int num = r.ReadInt32();
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
                float life = r.ReadSingle();
                string addition = r.ReadString(), upgraded = r.ReadString(), gem = r.ReadString();
                float extra = r.ReadSingle();
                if (Find(uid) != null || Santhai.itemManager == null) return;

                _applying = true;
                ItemDrop copy;
                try
                {
                    copy = string.IsNullOrEmpty(upgraded)
                        ? Santhai.itemManager.DropItem(key, num, pos, false, false, life > 0f ? life : 60f, addition)
                        : Santhai.itemManager.DropItemWithUpgradedData(key, num, pos, false, false, life > 0f ? life : 60f, addition, upgraded, extra, false, false);
                }
                finally { _applying = false; }
                if (copy == null) return;
                copy.ItemUID = uid;
                copy.GemData = gem;
                copy.CanSave = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Bad ground-item message: {e.Message}"); }
        }

        private static ItemDrop Find(string uid)
        {
            foreach (var d in Object.FindObjectsOfType<ItemDrop>())
                if (d.ItemUID == uid) return d;
            return null;
        }

        private static void RemoveLocal(string uid)
        {
            var d = Find(uid);
            if (d == null) return;
            d.IsPickAble = false;
            Object.Destroy(d.gameObject);
        }

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix]
            [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem),
                typeof(ItemData), typeof(int), typeof(Vector3), typeof(bool), typeof(bool), typeof(float), typeof(string),
                typeof(Vector2), typeof(bool), typeof(bool), typeof(string), typeof(string))]
            private static void AfterDrop(ItemDrop __result) => Safe(() => AnnounceDrop(__result));

            [HarmonyPostfix, HarmonyPatch(typeof(ItemManager), "dropItemByUpgradedData")]
            private static void AfterDropUpgraded(ItemDrop __result) => Safe(() => AnnounceDrop(__result));

            private static readonly AccessTools.FieldRef<ItemDrop, bool> Picked = AccessTools.FieldRefAccess<ItemDrop, bool>("picked");

            [HarmonyPrefix, HarmonyPatch(typeof(ItemDrop), nameof(ItemDrop.Select))]
            private static void BeforePick(ItemDrop __instance, out bool __state) => __state = Picked(__instance);

            [HarmonyPostfix, HarmonyPatch(typeof(ItemDrop), nameof(ItemDrop.Select))]
            private static void AfterPick(ItemDrop __instance, bool __state)
            {
                if (!__state && Picked(__instance)) Safe(() => AnnouncePickup(__instance));
            }

            private static void Safe(System.Action a)
            {
                try { a(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Ground-item sync: {e.Message}"); }
            }
        }
    }
}
