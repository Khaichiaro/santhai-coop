using System;
using System.IO;
using System.Text;

namespace SanthaiCoop
{
    internal enum MsgType : byte
    {
        /// <summary>Sent by each side once a session starts: protocol version + mod version.</summary>
        Hello = 1,
        /// <summary>Carries the sender's timestamp; the other side echoes it back as Pong.</summary>
        Ping = 2,
        Pong = 3,

        // Player-owned messages: [type][ulong owner][payload]. Clients send their own; the host relays to everyone else.
        /// <summary>Unreliable, ~15/s: scene, position, facing, animator state.</summary>
        PlayerState = 10,
        /// <summary>Reliable, on change: every rig object's active flag and sprite.</summary>
        Appearance = 11,
        /// <summary>Reliable: one chat line.</summary>
        Chat = 12,
        /// <summary>Reliable: an item appeared on the ground (in the host's world).</summary>
        ItemSpawn = 13,
        /// <summary>Reliable: someone picked up a ground item.</summary>
        ItemTaken = 14,
        /// <summary>Reliable: a world object (tree, rock, crate...) was destroyed.</summary>
        ObjDestroyed = 15,
        /// <summary>Reliable: a world object was hit (so everyone sees the same hit effect).</summary>
        ObjHit = 16,
        /// <summary>Reliable, relayed: something was placed (furniture, seed, chest...): one save-format line.</summary>
        PlacedAdd = 17,
        /// <summary>Reliable, relayed: a placed thing was picked up / harvested / broken (key).</summary>
        PlacedRemove = 18,
        /// <summary>Reliable, relayed: a placed thing's data changed (key, data).</summary>
        PlacedData = 19,

        /// <summary>Host -> clients, ~1/s: game clock, rain, whether /tp is allowed.</summary>
        WorldState = 20,
        /// <summary>Host -> clients, ~10/s, unreliable: the monsters in the host's map.</summary>
        MonsterState = 30,
        /// <summary>Client -> host, reliable: "I hit monster N for X HP".</summary>
        MonsterHit = 31,
        /// <summary>Host -> clients, reliable: monster N died, killed by player K.</summary>
        MonsterDeath = 32,
        /// <summary>Reliable, relayed: the map's controller says one of its monsters hit player P (for P to apply).</summary>
        MonsterAttack = 33,
        /// <summary>Unreliable, relayed, ~5/s: the map controller's villagers (position, facing, animation).</summary>
        VillagerState = 34,
        /// <summary>Host -> one client, reliable, chunked: that friend's character file for the host's world (or none).</summary>
        CharOffer = 40,
        /// <summary>Client -> host, reliable, chunked: our character file for the host's world, after a save.</summary>
        CharUpload = 41,
        /// <summary>Host -> clients, reliable: the host just saved; everyone saves too (their character goes to the host).</summary>
        SaveNow = 42,
        /// <summary>Host -> one client, reliable: every world object destroyed so far, per map.</summary>
        ObjRecords = 43,
        /// <summary>Host -> clients, reliable: the host went back to the main menu; leave its world now.</summary>
        WorldClosed = 44,
        /// <summary>Client -> host, reliable: shared purse changed by +/- N on our side (seq, delta).</summary>
        MoneyDelta = 45,
        /// <summary>Host -> clients, reliable: the shared purse's total (and the friend change it includes).</summary>
        MoneyTotal = 46,
        /// <summary>Host -> client(s), reliable: every placed thing in the host's world (game save format).</summary>
        PlacedFull = 47,
        /// <summary>Player-owned, reliable: a chest's whole contents changed (id, has, text). Host also answers asks with it.</summary>
        ChestData = 48,
        /// <summary>Client -> host, reliable: which chests are in the map we just entered (id, suffix, global)*.</summary>
        ChestAsk = 49,
        /// <summary>Client -> host, reliable: which items lie on the ground in the map we just entered (scene).</summary>
        ItemAsk = 50,
        /// <summary>Player-owned, reliable: we are talking to / using this villager (scene, controller id, on).</summary>
        VillagerHold = 51,
        /// <summary>Player-owned, unreliable: the map controller's buff boxes (scene, n, (id, x, y, z)*).</summary>
        BuffBoxes = 52,
        /// <summary>Player-owned, reliable: we picked up the controller's buff box (scene, id).</summary>
        BuffBoxTaken = 53,
        /// <summary>Player-owned, reliable: how the controller's monsters / villagers look (parts on/off, sprites, colours).</summary>
        Looks = 54,
        /// <summary>Player-owned, reliable: a harvestable monster corpse (where, kind, boss?, what is left). Host also answers asks.</summary>
        CorpseNew = 55,
        /// <summary>Player-owned, reliable: we harvested from corpse X, N left (normal corpse: it is ours now).</summary>
        CorpseTake = 56,
        /// <summary>Host-owned, reliable: corpse X is gone for everyone.</summary>
        CorpseGone = 57,
        /// <summary>Client -> host, reliable: which corpses lie in the map we just entered (scene).</summary>
        CorpseAsk = 58,
        /// <summary>Player-owned (the map controller), reliable: one of its monsters took a hit (net id, damage, crit, who).</summary>
        MonsterFx = 59,
        /// <summary>Player-owned, reliable: an effect on the sender's character (level up...).</summary>
        PlayerFx = 60,
        /// <summary>Player-owned, unreliable, 10/s: where an item we dropped is while it flies / rolls (our physics).</summary>
        ItemMove = 61,
        /// <summary>Player-owned, reliable: where that item came to rest.</summary>
        ItemRest = 62,
        /// <summary>Player-owned, reliable: we got into / out of bed (on, scene, bed x, y).</summary>
        SleepState = 63,
        /// <summary>Host-owned, reliable: everyone is in bed: sleep now.</summary>
        SleepNow = 64,
        /// <summary>Player-owned, reliable: our house's state (upgraded or not), now and then.</summary>
        HouseState = 65,
        /// <summary>Player-owned, reliable: an effect our action made (scene, id, prefab, where, particles playing).</summary>
        EffectSpawn = 66,
        /// <summary>Player-owned, reliable: that effect is gone.</summary>
        EffectGone = 67,
        /// <summary>Player-owned, unreliable: where a moving effect of ours is now.</summary>
        EffectMove = 68,
        /// <summary>Player-owned, unreliable: a sound our action made (scene, clip, 2D?, where, volume).</summary>
        EffectSound = 69,
        /// <summary>Player-owned, reliable: a damage number / pop-up word over our player (scene, kind, text, where, colour).</summary>
        EffectText = 70,
        /// <summary>Player-owned, reliable: what our character said (top-right line).</summary>
        EffectSpeech = 71,
        /// <summary>Player-owned, reliable: a hand-picked thing in a map (map, key, left, grow time, raw, raw time).</summary>
        PickState = 72,
        /// <summary>Host-owned, reliable: every map's picked things (count, then PickState entries).</summary>
        PickFull = 73,
        /// <summary>Player-owned, reliable: a monster of ours attacks (scene, net id, action type).</summary>
        MonsterAct = 74,
        /// <summary>Player-owned, unreliable: where the remains of something we broke are now (scene, id, x, y, rot).</summary>
        ObjFall = 75,
        /// <summary>Player-owned, reliable: Storm Ritual cast by a friend (seconds of rain): the host's world rains.</summary>
        RainCall = 76,
        /// <summary>Player-owned, reliable: Magic Fertilizer on a crop (map, x, y, value, set time, duration).</summary>
        FertGive = 77,
        /// <summary>Player-owned, unreliable: our skill helpers here (map, count, then id, name, double, x, y, z, scale x, anim hash, time).</summary>
        SummonState = 78,
        /// <summary>Player-owned, reliable: what one of our skill helpers looks like (map, id, look).</summary>
        SummonLook = 79,
        /// <summary>Player-owned, reliable: we bumped into someone's cart (owner, id, direction): their real cart is pushed.</summary>
        LivePush = 80,
        /// <summary>Player-owned, reliable: one of our live objects is gone (kind, id).</summary>
        LiveGone = 81,
        /// <summary>Player-owned, reliable: "Swap" on the controller's monster (controller, map, net id).</summary>
        MonsterWarp = 82,
        /// <summary>Player-owned, reliable: a monster here hit someone's helper (owner, id, damage, pure, crit).</summary>
        LiveHit = 83,
        /// <summary>Host-owned, reliable, to one friend: every item lying in a map (scene, count, ids).</summary>
        ItemList = 84,
        /// <summary>Player-owned, reliable: we are hidden from monsters or not (bool).</summary>
        PlayerHide = 85,
        /// <summary>Player-owned, reliable: stun / push-lock on the controller's monster (controller, map, net id, kind, time).</summary>
        MonsterStun = 86,
        /// <summary>Player-owned, reliable: the Businessman's balloon waits in this map (map).</summary>
        BalloonHere = 87,
        /// <summary>Player-owned, reliable: our pets / followers left to stay in maps (count, then uid, kind, name, map, x, y).</summary>
        StayList = 88,
        /// <summary>Player-owned, reliable: we called a person who was with another player (key): they let go.</summary>
        NpcTake = 89,
        /// <summary>Host-owned, reliable: the host's story events (count, then keys): map things shown by progress follow them.</summary>
        HostEvents = 90,
        /// <summary>Player-owned, reliable: byte flags of the dock skills we have (1 = Rafter's raft, 2 = Captain's boat).</summary>
        DockSkills = 91,
        /// <summary>Player-owned, reliable: done to someone's farm animal (target owner, uid, act: 1 collected, 2 healed).</summary>
        AnimalAct = 92,
        /// <summary>Player-owned, reliable, for the host: a feeding trough changed here (key, change, max).</summary>
        TroughDelta = 93,
        /// <summary>Player-owned, reliable, for the host: the map's owner's trough level to start from (key, level, max).</summary>
        TroughSeed = 94,
        /// <summary>Host-owned, reliable: trough levels (count, then key, level, max).</summary>
        TroughLevel = 95,
        /// <summary>A farm animal handed from one player's list to another's (give to the host / take / answers).</summary>
        AnimalHand = 96,
        /// <summary>Player-owned, reliable: upgraded pens (count, then building keys); to the host from whoever upgraded, from the host the world's list.</summary>
        FarmUpgrades = 97,
        /// <summary>Player-owned, reliable: the pen we are in ("scene#building key", or empty).</summary>
        PenHere = 98,
        /// <summary>Player-owned, reliable: one-of-a-kind bosses (ushort, bit per boss) we beat already, ones we are ready for, and fights we joined.</summary>
        BossProgress = 99,
        /// <summary>Player-owned, reliable: we go into a boss map; the listed players who still need the boss come too (scene, time, key, ids).</summary>
        BossWarp = 100,
        /// <summary>Player-owned, reliable, from a boss map's controller: the boss died (scene, key); those there who still needed it get the kill.</summary>
        BossDown = 101,
        /// <summary>A hit on a one-of-a-kind target that every machine has on its own: scene, key, health lost, health after.</summary>
        BossHit = 102,
        Wedding = 103,
        /// <summary>Player-owned, reliable: who has Chef J / Chin now and who married it (one each in the world): key, holder, spouse, seq.</summary>
        SpouseState = 104,
        /// <summary>Host -> one client, reliable, on joining: the host's Mods-folder mods (name, single dll?, plugins, size, hash of the dlls, file count).</summary>
        ModList = 105,
        /// <summary>Client -> host, reliable: send me these mods (names).</summary>
        ModAsk = 106,
        /// <summary>Host -> one client, reliable, chunked: a piece of one file of a mod (name, file n of m, path in the mod, total, offset, bytes).</summary>
        ModFile = 107,
    }

    internal static class Protocol
    {
        public static byte[] Hello()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)MsgType.Hello);
            w.Write(Plugin.ProtocolVersion);
            w.Write(Plugin.Version);
            return ms.ToArray();
        }

        public static byte[] Ping(long timestamp) => WithLong(MsgType.Ping, timestamp);
        public static byte[] Pong(long timestamp) => WithLong(MsgType.Pong, timestamp);

        private static byte[] WithLong(MsgType type, long value)
        {
            var buf = new byte[9];
            buf[0] = (byte)type;
            BitConverter.GetBytes(value).CopyTo(buf, 1);
            return buf;
        }

        public static long ReadLong(byte[] data) => BitConverter.ToInt64(data, 1);

        public static void ReadHello(byte[] data, out int protocol, out string modVersion)
        {
            using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
            protocol = r.ReadInt32();
            modVersion = r.ReadString();
        }

        // ---------------------------------------------------------------- player-owned messages

        public static bool IsPlayerOwned(MsgType type) =>
            type == MsgType.PlayerState || type == MsgType.Appearance || type == MsgType.Chat ||
            type == MsgType.ItemSpawn || type == MsgType.ItemTaken || type == MsgType.ObjDestroyed || type == MsgType.ObjHit ||
            type == MsgType.MonsterState || type == MsgType.MonsterHit || type == MsgType.MonsterDeath || type == MsgType.MonsterAttack ||
            type == MsgType.PlacedAdd || type == MsgType.PlacedRemove || type == MsgType.PlacedData ||
            type == MsgType.VillagerState || type == MsgType.ChestData || type == MsgType.VillagerHold ||
            type == MsgType.BuffBoxes || type == MsgType.BuffBoxTaken || type == MsgType.Looks ||
            type == MsgType.CorpseNew || type == MsgType.CorpseTake || type == MsgType.CorpseGone ||
            type == MsgType.MonsterFx || type == MsgType.PlayerFx || type == MsgType.ItemMove || type == MsgType.ItemRest ||
            type == MsgType.SleepState || type == MsgType.SleepNow || type == MsgType.HouseState ||
            type == MsgType.EffectSpawn || type == MsgType.EffectGone || type == MsgType.EffectMove || type == MsgType.EffectSound ||
            type == MsgType.EffectText || type == MsgType.EffectSpeech ||
            type == MsgType.PickState || type == MsgType.PickFull || type == MsgType.MonsterAct || type == MsgType.ObjFall ||
            type == MsgType.RainCall || type == MsgType.FertGive || type == MsgType.SummonState || type == MsgType.SummonLook || type == MsgType.LivePush ||
            type == MsgType.LiveGone || type == MsgType.MonsterWarp || type == MsgType.LiveHit || type == MsgType.ItemList ||
            type == MsgType.PlayerHide || type == MsgType.MonsterStun || type == MsgType.BalloonHere || type == MsgType.StayList || type == MsgType.NpcTake || type == MsgType.HostEvents || type == MsgType.DockSkills ||
                   type == MsgType.AnimalAct || type == MsgType.TroughDelta || type == MsgType.TroughSeed || type == MsgType.TroughLevel || type == MsgType.AnimalHand ||
                   type == MsgType.FarmUpgrades || type == MsgType.PenHere ||
                   type == MsgType.BossProgress || type == MsgType.BossWarp || type == MsgType.BossDown || type == MsgType.BossHit ||
                   type == MsgType.Wedding || type == MsgType.SpouseState;

        public static bool IsReliable(MsgType type) =>
            type != MsgType.PlayerState && type != MsgType.MonsterState && type != MsgType.VillagerState && type != MsgType.BuffBoxes && type != MsgType.ItemMove && type != MsgType.EffectMove && type != MsgType.EffectSound && type != MsgType.ObjFall && type != MsgType.SummonState;

        public static byte[] WorldState(long gameTime, bool raining, float rainLeft, bool allowCommands)
        {
            using var ms = new MemoryStream(32);
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.WorldState);
            w.Write(gameTime);
            w.Write(raining);
            w.Write(rainLeft);
            w.Write(allowCommands);
            w.Flush();
            return ms.ToArray();
        }

        public static void ReadWorldState(byte[] data, out long gameTime, out bool raining, out float rainLeft, out bool allowCommands)
        {
            using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
            gameTime = r.ReadInt64();
            raining = r.ReadBoolean();
            rainLeft = r.ReadSingle();
            allowCommands = r.ReadBoolean();
        }

        public static byte[] Chat(ulong owner, string text)
        {
            using var w = BeginOwned(MsgType.Chat, owner, out var ms);
            w.Write(text);
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>Starts a player-owned message; write the payload after this.</summary>
        public static BinaryWriter BeginOwned(MsgType type, ulong owner, out MemoryStream ms)
        {
            ms = new MemoryStream(256);
            var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)type);
            w.Write(owner);
            return w;
        }

        public static ulong ReadOwner(byte[] data) => BitConverter.ToUInt64(data, 1);

        /// <summary>Rewrites the owner field (the host stamps the real sender so clients cannot pose as others).</summary>
        public static void SetOwner(byte[] data, ulong owner) => BitConverter.GetBytes(owner).CopyTo(data, 1);

        public static BinaryReader OpenPayload(byte[] data) =>
            new BinaryReader(new MemoryStream(data, 9, data.Length - 9), Encoding.UTF8);
    }
}
