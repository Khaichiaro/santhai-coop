using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Every player upgrades their own house (the game's "UPGRADED" flag is per character, and so are its quests).
    /// The game shows a house by the flag of whoever is looking; in a shared world each house shows its owner's:
    ///  - every player tells the others whether their house is upgraded;
    ///  - the game's house pieces (yard house, house inside) follow the owner's flag, copies of houses too;
    ///  - only the owner can upgrade a house (the upgrade sign on someone else's house does nothing).
    /// </summary>
    internal static class HouseLevels
    {
        private const string Flag = "UPGRADED";

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        private static readonly Dictionary<ulong, bool> _upgraded = new Dictionary<ulong, bool>();
        private static bool? _sent;
        private static float _sentFarm = -1f;
        private static float _nextCheck, _resendAt;

        private static bool LocalUpgraded => Santhai.playerManager != null && Santhai.playerManager.IsEvented(Flag);

        internal static bool Upgraded(ulong id) => id == Me ? LocalUpgraded : _upgraded.TryGetValue(id, out bool b) && b;

        private static bool Shared => CoopFlow.InSharedSession && S != null && S.Peers.Count > 0;

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _upgraded.Clear(); _sent = null; return; }
            if (!CoopFlow.InSharedSession || Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 1f;
            // Inside someone else's house: its look follows their latest state.
            if (HomeMaps.InOthersHouse) { var inside = Object.FindObjectOfType<UpgradeHouse>(); if (inside != null) inside.Upgrade(); }
            bool now = LocalUpgraded;
            float farm = CropOwners.LocalSkill;
            if (_sent == now && Mathf.Approximately(_sentFarm, farm) && Time.unscaledTime < _resendAt) return; // also now and then, for players who just came
            _sent = now;
            _sentFarm = farm;
            _resendAt = Time.unscaledTime + 10f;
            using var w = Protocol.BeginOwned(MsgType.HouseState, Me, out var ms);
            w.Write(now);
            w.Write(farm); // our farming skill: crops we plant grow at our speed on every screen
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                bool up = r.ReadBoolean();
                if (r.BaseStream.Position < r.BaseStream.Length) CropOwners.SetSkill(owner, r.ReadSingle());
                if (!_upgraded.TryGetValue(owner, out bool was) || was != up)
                    Plugin.Log.LogInfo($"{S.NameOf(new Steamworks.CSteamID(owner))}'s house: {(up ? "upgraded" : "not upgraded")}.");
                _upgraded[owner] = up;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"House state: {e.Message}"); }
        }

        /// <summary>Whose house this piece belongs to (us when not in the shared world).</summary>
        internal static ulong OwnerOf(Component c)
        {
            if (!Shared || c == null) return Me;
            var tag = c.GetComponentInParent<HouseOwnerTag>();
            if (tag != null) return tag.Owner;
            string scene = SceneManager.GetActiveScene().name;
            if (scene == "home" && HouseYard.YardHouseOwner != 0) return HouseYard.YardHouseOwner;
            if (HomeMaps.IsHouseScene(scene)) return HomeMaps.Owner;
            return Me;
        }

        private static void Show(GameObject[] on, GameObject[] off, bool up)
        {
            if (on != null) foreach (var g in on) if (g != null && g.activeSelf != up) g.SetActive(up);
            if (off != null) foreach (var g in off) if (g != null && g.activeSelf == up) g.SetActive(!up);
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>The yard house's pieces: by its owner's flag.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(UpgradedHouse), "enabled")]
            private static bool BeforeYardHouse(UpgradedHouse __instance)
            {
                try
                {
                    ulong owner = OwnerOf(__instance);
                    if (owner == Me) return true;
                    Show(__instance.EnableObjects, __instance.DisableObjects, Upgraded(owner));
                    return false;
                }
                catch { return true; }
            }

            /// <summary>The house inside: by its owner's flag.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(UpgradeHouse), nameof(UpgradeHouse.Upgrade))]
            private static bool BeforeInside(UpgradeHouse __instance)
            {
                try
                {
                    ulong owner = OwnerOf(__instance);
                    if (owner == Me || __instance.Houses == null || __instance.Houses.Length < 2) return true;
                    bool up = Upgraded(owner);
                    __instance.Houses[0].SetActive(!up);
                    __instance.Houses[1].SetActive(up);
                    return false;
                }
                catch { return true; }
            }

            /// <summary>Only the owner upgrades a house.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(HouseUpgrader), nameof(HouseUpgrader.OpenUpgrader))]
            private static bool BeforeUpgrader(HouseUpgrader __instance)
            {
                try
                {
                    if (OwnerOf(__instance) == Me) return true;
                    CoopChat.Instance?.System(Lang.T("อัพเกรดได้แค่บ้านของตัวเอง", "You can only upgrade your own house"));
                    return false;
                }
                catch { return true; }
            }
        }
    }

    /// <summary>Marks a copied house piece (upgrade sign...) with its owner.</summary>
    internal class HouseOwnerTag : MonoBehaviour
    {
        public ulong Owner;
    }
}
