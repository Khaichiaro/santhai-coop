using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Phase 2: one shared purse for worlds created with "เงิน: ใช้ร่วมกัน".
    /// The purse is the host's own money. The game changes money in many places (shops, loot, crafting...), so instead
    /// of hooking each one every machine watches its own player's money:
    /// - a friend's change (+/-) is sent to the host, which adds it to the purse and sends the new total to everyone;
    /// - the host's own changes go out as a new total straight away, and the total is repeated every 2 s.
    /// A friend's changes the host hasn't confirmed yet stay on top of the total, so nothing flickers or gets lost.
    /// </summary>
    internal static class MoneySync
    {
        private static int _hostLast = int.MinValue;
        private static float _nextHostBroadcast;

        // friend side
        private static int _lastSeen = int.MinValue; // money right after our last own adjustment (MinValue = not synced yet)
        private static int _seq;
        private static readonly SortedDictionary<int, int> _pending = new SortedDictionary<int, int>();

        private static CharacterInventory Bag =>
            Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.Inventory : null;

        /// <summary>Shared purse in effect for us right now.</summary>
        internal static bool Active
        {
            get
            {
                var s = CoopSession.Instance;
                if (s == null || !s.InLobby || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene || Bag == null) return false;
                return s.IsHost ? MpWorlds.CurrentWorld != null && MpWorlds.CurrentWorld.SharedMoney
                                : CoopFlow.Instance != null && CoopFlow.Instance.HostSharedMoney;
            }
        }

        internal static void Tick()
        {
            if (!Active) { Reset(); return; }
            var s = CoopSession.Instance;
            var bag = Bag;
            if (s.IsHost)
            {
                if (bag.Money != _hostLast || Time.unscaledTime >= _nextHostBroadcast)
                {
                    _hostLast = bag.Money;
                    _nextHostBroadcast = Time.unscaledTime + 2f;
                    SendTotal(0, 0);
                }
                return;
            }

            if (_lastSeen == int.MinValue) return; // wait for the host's first total
            SendLocalChange();
        }

        /// <summary>
        /// A character just created for this world brings its starting money into the purse (once per character:
        /// remembered in its own save, so rejoining never adds it again).
        /// </summary>
        private static void AddStartingMoneyOnce()
        {
            var pm = Santhai.playerManager;
            string uid = pm != null ? pm.PlayerUID : null;
            string world = MpWorlds.LobbyWorldUid;
            if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(world)) return;
            string key = uid + "_COOP_PURSE";
            if (SaveTool.GetString(key, "") == world) return;     // already added
            SaveTool.SetString(key, world);
            if (!CoopFlow.EnteredAsNewCharacter) return;          // only characters made for this world
            int mine = Bag.Money;
            if (mine <= 0) return;
            int s = ++_seq;
            _pending[s] = mine;
            var buf = new byte[9];
            buf[0] = (byte)MsgType.MoneyDelta;
            System.BitConverter.GetBytes(s).CopyTo(buf, 1);
            System.BitConverter.GetBytes(mine).CopyTo(buf, 5);
            CoopSession.Instance.SendToHost(buf, reliable: true);
            CoopSession.Instance.Log($"Added your starting money ({mine}) to the shared purse.");
        }

        /// <summary>Friend: send whatever our money did since we last looked.</summary>
        private static void SendLocalChange()
        {
            var bag = Bag;
            int delta = bag.Money - _lastSeen;
            if (delta == 0) return;
            int seq = ++_seq;
            _pending[seq] = delta;
            _lastSeen = bag.Money;
            var buf = new byte[9];
            buf[0] = (byte)MsgType.MoneyDelta;
            System.BitConverter.GetBytes(seq).CopyTo(buf, 1);
            System.BitConverter.GetBytes(delta).CopyTo(buf, 5);
            CoopSession.Instance.SendToHost(buf, reliable: true);
        }

        private static void Reset()
        {
            _hostLast = int.MinValue;
            _lastSeen = int.MinValue;
            _pending.Clear();
        }

        /// <summary>Host -> everyone: the purse now holds this much (and which friend change it includes).</summary>
        private static void SendTotal(ulong forOwner, int seq)
        {
            using var ms = new MemoryStream(24);
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.MoneyTotal);
            w.Write(Bag.Money);
            w.Write(forOwner);
            w.Write(seq);
            w.Flush();
            CoopSession.Instance.Broadcast(ms.ToArray(), reliable: true);
        }

        /// <summary>Host: a friend's money changed by <c>delta</c>.</summary>
        internal static void OnDelta(ulong from, byte[] data)
        {
            if (!Active || !CoopSession.Instance.IsHost || data.Length < 9) return;
            int seq = System.BitConverter.ToInt32(data, 1);
            int delta = System.BitConverter.ToInt32(data, 5);
            var bag = Bag;
            bag.Money = Mathf.Max(0, bag.Money + delta);
            _hostLast = bag.Money;
            _nextHostBroadcast = Time.unscaledTime + 2f;
            SendTotal(from, seq);
        }

        /// <summary>Friend: the purse's new total.</summary>
        internal static void OnTotal(byte[] data)
        {
            if (!Active || CoopSession.Instance.IsHost || data.Length < 17) return;
            using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
            int total = r.ReadInt32();
            ulong forOwner = r.ReadUInt64();
            int seq = r.ReadInt32();
            if (_lastSeen != int.MinValue) SendLocalChange(); // a change this very frame must not be overwritten
            else AddStartingMoneyOnce();
            if (forOwner == CoopSession.Instance.Me.m_SteamID)
            {
                var done = new List<int>();
                foreach (var k in _pending.Keys) if (k <= seq) done.Add(k);
                foreach (var k in done) _pending.Remove(k);
            }
            int unconfirmed = 0;
            foreach (var d in _pending.Values) unconfirmed += d;
            var bag = Bag;
            bag.Money = Mathf.Max(0, total + unconfirmed);
            _lastSeen = bag.Money;
        }
    }
}
