using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Lets monsters fight every player, not just the one whose machine runs them.
    /// On the machine that controls a map's monsters, each other player standing there gets an invisible stand-in
    /// (<see cref="PlayerProxy"/>): tagged "Player", with a trigger collider and HP, following that player's position.
    /// Monsters pick targets and swing at it exactly as at a real player. Whatever hits the stand-in is not applied there;
    /// it is sent to that player's machine and applied to their real character through the game's own attack code
    /// (blocking, dodging, knock-back, damage numbers). Monster copies on other machines never deal damage themselves.
    /// </summary>
    internal static class PlayerProxies
    {
        private static readonly Dictionary<ulong, PlayerProxy> _proxies = new Dictionary<ulong, PlayerProxy>();
        private static readonly List<(ulong id, float arrivedAt)> _here = new List<(ulong, float)>();
        private static readonly List<ulong> _gone = new List<ulong>();

        /// <summary>The stand-in of player <paramref name="id"/> in this map (null if none).</summary>
        internal static PlayerProxy ProxyOf(ulong id) => _proxies.TryGetValue(id, out var p) && p != null ? p : null;

        /// <summary>True while we apply a monster hit sent by the controller (lets a monster copy hit us).</summary>
        internal static bool ApplyingRemoteAttack;

        /// <summary>Called every frame by MonsterSync. <paramref name="controlling"/> = we run this map's monsters.</summary>
        internal static void Tick(bool controlling)
        {
            if (!controlling || PlayerSync.Instance == null) { Clear(); return; }

            _here.Clear();
            PlayerSync.Instance.OthersInScene(HomeMaps.Current, _here);
            var local = Santhai.playerManager != null ? Santhai.playerManager.Player : null;

            foreach (var (id, _) in _here)
            {
                if (!PlayerSync.Instance.TryGetPlayer(id, out _, out Vector3 pos)) continue;
                if (!_proxies.TryGetValue(id, out var proxy) || proxy == null)
                {
                    proxy = PlayerProxy.Create(id, local);
                    _proxies[id] = proxy;
                }
                proxy.transform.position = pos;
                bool alive = PlayerSync.Instance.IsAlive(id);
                proxy.IsAlive = alive;
                proxy.IsWildWalked = CombatSync.IsHidden(id); // hidden (Aspect of Cat...): the monsters skip them
                proxy.HealthPoint = alive ? proxy.HealthPointMax : 0f;
            }

            _gone.Clear();
            foreach (var kv in _proxies)
            {
                bool present = false;
                foreach (var (id, _) in _here) if (id == kv.Key) { present = true; break; }
                if (!present || kv.Value == null) _gone.Add(kv.Key);
            }
            foreach (var id in _gone)
            {
                if (_proxies.TryGetValue(id, out var p) && p != null) Object.Destroy(p.gameObject);
                _proxies.Remove(id);
            }
        }

        internal static void Clear()
        {
            if (_proxies.Count == 0) return;
            foreach (var p in _proxies.Values) if (p != null) Object.Destroy(p.gameObject);
            _proxies.Clear();
        }

        internal static bool IsProxy(GameObject go) => go != null && go.GetComponent<PlayerProxy>() != null;

        // ------------------------------------------------------------------ controller -> target player

        /// <summary>A monster hit a stand-in: send the hit to that player.</summary>
        internal static void Forward(PlayerProxy proxy, DamagePackage dm)
        {
            var s = CoopSession.Instance;
            if (s == null || dm == null) return;
            int attackerNetId = MonsterSync.Instance != null ? MonsterSync.Instance.NetIdOf(dm.Attacker) : 0;
            using var w = Protocol.BeginOwned(MsgType.MonsterAttack, s.Me.m_SteamID, out var ms);
            w.Write(proxy.Owner);
            w.Write(HomeMaps.Current);
            w.Write(attackerNetId);
            w.Write(dm.Damage); w.Write(dm.DamagePercent); w.Write(dm.MinimumDamage);
            w.Write((int)dm.Type); w.Write(dm.PureDamage); w.Write(dm.Infected);
            w.Write(dm.CriticalDamage); w.Write(dm.LevelDamage);
            w.Write(dm.Force.x); w.Write(dm.Force.y);
            w.Write(dm.ActionAfterHit); w.Write(dm.Team);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>The map's controller says one of its monsters hit us.</summary>
        internal static void Receive(ulong owner, byte[] data)
        {
            var s = CoopSession.Instance;
            if (s == null || !CoopFlow.InSharedWorld || owner != MonsterSync.MapController) return;
            var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (player == null || !player.IsAlive) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                if (r.ReadUInt64() != s.Me.m_SteamID) return;
                if (r.ReadString() != HomeMaps.Current) return;
                int netId = r.ReadInt32();
                var pkg = new DamagePackage
                {
                    Damage = r.ReadSingle(), DamagePercent = r.ReadSingle(), MinimumDamage = r.ReadSingle(),
                    Type = (DamagesType)r.ReadInt32(), PureDamage = r.ReadBoolean(), Infected = r.ReadSingle(),
                    CriticalDamage = r.ReadSingle(), LevelDamage = r.ReadInt32(),
                    Force = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f),
                    ActionAfterHit = r.ReadBoolean(), Team = r.ReadInt32(),
                    ByNPC = true, FromPlayer = false, CanLifeSteal = false,
                };
                var attacker = MonsterSync.Instance != null ? MonsterSync.Instance.PuppetNpc(netId) : null;
                pkg.Attacker = attacker;
                pkg.IsMissing = player.IsEvasion(attacker);
                ApplyingRemoteAttack = true;
                try
                {
                    // Through the monster copy when we have it: blocking, knock-back direction, "who hit me".
                    if (attacker != null) attacker.ApplyAttack(pkg, player.gameObject);
                    else player.ApplyDamage(pkg);
                }
                finally { ApplyingRemoteAttack = false; }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster hit from the map's controller failed: {e.Message}"); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Monster copies (puppets) never hurt anyone on their own: the controller's monster does.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.ApplyAttack))]
            private static bool BeforeApplyAttack(CharacterSystem __instance) =>
                ApplyingRemoteAttack || __instance == null || __instance.GetComponent<MonsterPuppet>() == null;

            /// <summary>
            /// Anything a monster copy throws or swings at us (projectiles too) is ignored: the controller's real monster
            /// is the one that hits, and that hit arrives by message.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.ApplyDamage))]
            private static bool BeforePlayerDamage(DamagePackage dm) =>
                ApplyingRemoteAttack || dm == null || dm.Attacker == null || dm.Attacker.GetComponent<MonsterPuppet>() == null;

            /// <summary>A stand-in touching a dropped item must not pick it up for the local player.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ItemDrop), "pickedItem")]
            private static bool BeforeAutoPick(GameObject picker) => !IsProxy(picker);

            private static bool NotProxy(Component c) => c == null || !IsProxy(c.gameObject);

            // "Player" triggers that would act for the local player if a stand-in walked into them
            // (teleporters, buffs on the ground, ruins, carts, one-way doors, mini-game bullets).
            [HarmonyPrefix, HarmonyPatch(typeof(Teleporter), "OnTriggerEnter2D")] private static bool T1(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(BuffPicking), "OnTriggerEnter2D")] private static bool T2(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(Ruin), "OnTriggerEnter2D")] private static bool T3(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(OnlyEnter), "OnTriggerEnter2D")] private static bool T4(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(PusherCart), "OnTriggerEnter2D")] private static bool T5(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(PusherCart), "OnTriggerStay2D")] private static bool T6(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(EnemyBullet), "OnTriggerEnter2D")] private static bool T7(Collider2D __0) => NotProxy(__0);
            [HarmonyPrefix, HarmonyPatch(typeof(EnemyShip), "OnTriggerEnter2D")] private static bool T8(Collider2D __0) => NotProxy(__0);
        }
    }

    /// <summary>Invisible stand-in for another player on the machine that runs the map's monsters.</summary>
    internal class PlayerProxy : DamageManager
    {
        public ulong Owner;

        internal static PlayerProxy Create(ulong owner, PlayerCharacter like)
        {
            var go = new GameObject("SanthaiCoop.PlayerProxy." + owner) { tag = "Player" };
            if (like != null) go.layer = like.gameObject.layer;
            go.SetActive(false);
            var col = go.AddComponent<BoxCollider2D>();
            col.isTrigger = true; // no Rigidbody: doors / warps never fire for it
            var src = like != null ? like.GetComponent<BoxCollider2D>() : null;
            if (src != null) { col.size = src.size; col.offset = src.offset; }
            else { col.size = new Vector2(0.8f, 1.6f); col.offset = new Vector2(0f, 0.8f); }

            var p = go.AddComponent<PlayerProxy>();
            p.Owner = owner;
            p.Team = like != null ? like.Team : 0;
            p.HealthPointMax = p.HealthPoint = 100f;
            p.TankChance = like != null ? like.TankChance : 0.5f;
            p.MissChanceAll = 0f;        // dodging is rolled on the real player's machine
            p.DestroyType = DamagesType.Any;
            p.ArrowCanStick = false;
            p.HasFaceBlood = false;
            p.DestroyAfterDead = false;
            p.Name = "proxy";
            go.SetActive(true);
            return p;
        }

        /// <summary>Not applied here: sent to the real player.</summary>
        public override void ApplyDamage(DamagePackage dm)
        {
            if (dm == null || !IsAlive) return;
            try { PlayerProxies.Forward(this, dm); }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Forwarding a monster hit failed: {e.Message}"); }
        }

        public override void OnHPChange() { }
        public override void Dead(bool copytransfrom) { }
    }
}
