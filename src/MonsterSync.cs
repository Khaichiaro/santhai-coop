using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Shared monsters, one controller per map: the host when it is in that map, otherwise the player with the lowest
    /// Steam ID standing there. Alone in a map, your own monsters simply run as in single player.
    /// Controller: its monsters run as normal; ~10x a second it sends every monster in its map (position, facing,
    /// animation, HP). Everyone else in that map switches their own monsters off and shows "puppets" copying the
    /// controller's. Hitting a puppet sends the damage to the controller, which applies it to the real monster.
    /// Death: the controller decides; everyone who hit it gets the same EXP, the killer gets the loot (into the bag).
    /// All monster messages travel through the host like other player messages.
    /// </summary>
    internal class MonsterSync : MonoBehaviour
    {
        public static MonsterSync Instance { get; private set; }

        private const float SendInterval = 1f / 30f;
        private const float PuppetTimeout = 4f; // host hitches / loading screens shouldn't make monsters blink out
        private const int PerMessage = 24;

        // ---- host
        private readonly Dictionary<int, int> _netIdByInstance = new Dictionary<int, int>();
        private readonly Dictionary<int, NPCCharacter> _byNetId = new Dictionary<int, NPCCharacter>();
        /// <summary>netId -> the friend whose hit took the monster's last HP (host side).</summary>
        private readonly Dictionary<int, ulong> _remoteKiller = new Dictionary<int, ulong>();
        /// <summary>netId -> everyone who damaged it (they all get the same EXP).</summary>
        private readonly Dictionary<int, HashSet<ulong>> _hitters = new Dictionary<int, HashSet<ulong>>();
        private int _nextNetId = 1;
        private float _nextSend;

        // ---- friend
        private readonly Dictionary<int, Puppet> _puppets = new Dictionary<int, Puppet>();

        /// <summary>Controller: the monsters we report (net id -> ours).</summary>
        internal IEnumerable<KeyValuePair<int, NPCCharacter>> ControlledMonsters
        {
            get { foreach (var kv in _byNetId) if (kv.Value != null && kv.Value.IsAlive && kv.Value.gameObject.activeInHierarchy) yield return kv; }
        }
        internal IEnumerable<NPCCharacter> PuppetNpcs { get { foreach (var p in _puppets.Values) if (p != null && p.Npc != null) yield return p.Npc; } }
        private readonly Dictionary<string, GameObject> _templates = new Dictionary<string, GameObject>();
        /// <summary>Our own monsters we switched off here (to see if the game switches one back on).</summary>
        private readonly HashSet<int> _putAway = new HashSet<int>();
        private float _nextLocalSweep;

        /// <summary>Set while a puppet is being killed on the host's word (lets it die and, for the killer, drop loot).</summary>
        internal static bool ApplyingDeath;
        internal static bool DeathIsMine;
        /// <summary>Set while this machine's killer loot drops: items go straight into the bag.</summary>
        internal static bool DirectLoot;
        /// <summary>Friend side: did we hit the puppet that is dying now (EXP share)?</summary>
        private static bool _deathRewardsMe;

        private class Puppet
        {
            public int NetId;
            public string Key;
            public NPCCharacter Npc;
            public Animator Anim;
            public Rigidbody2D Body;
            public Vector3 Target;
            public int Face;
            public float Speed;
            public int StateHash;
            public float LastSeen;
            public float Hp, HpMax;
            public float ActUntil; // the attack trigger we set is taken back after this
            public int Flips, States; public float CountFrom; public bool Warned; // shaking check
            public int Pending, PendingSeen; // a new pose only once the controller keeps it (it may flick between two)
        }

        private void Awake() => Instance = this;
        private void OnEnable() => SceneManager.activeSceneChanged += OnSceneChanged;
        private void OnDisable() => SceneManager.activeSceneChanged -= OnSceneChanged;

        private void OnSceneChanged(Scene a, Scene b)
        {
            _netIdByInstance.Clear();
            _byNetId.Clear();
            _remoteKiller.Clear();
            _hitters.Clear();
            _puppets.Clear();     // the objects die with the old scene
            _noRemake.Clear();
            _templates.Clear(); _putAway.Clear();
            _dumped = false;
        }

        /// <summary>Who controls the monsters of the map we are in (0 = nobody else here: play them locally).</summary>
        public static ulong MapController { get; private set; }
        private static ulong _me;
        private static readonly List<(ulong id, float arrivedAt)> _others = new List<(ulong, float)>();

        private static void UpdateController()
        {
            var s = CoopSession.Instance;
            MapController = 0;
            if (s == null || !s.InLobby || !CoopFlow.InSharedMap || PlayerSync.Instance == null) return; // (from the moment the map stands)
            _me = s.Me.m_SteamID;
            _others.Clear();
            PlayerSync.Instance.OthersInScene(HomeMaps.Current, _others);
            if (_others.Count == 0) return;
            // Whoever entered the map first keeps it (their monsters stay); near-ties go to the host, then the lowest ID.
            // In a story boss map someone still needs, only they may (their game shows the boss).
            ulong host = s.HostId.m_SteamID;
            var only = BossGate.ControlNeeders(HomeMaps.Current, _me, _others);
            ulong best = 0;
            float bestAt = 0f;
            void Consider(ulong id, float at)
            {
                if (only != null && !only.Contains(id)) return;
                bool earlier = at < bestAt - 1f;
                bool tie = Mathf.Abs(at - bestAt) <= 1f;
                if (best == 0 || earlier || (tie && (id == host || (best != host && id < best)))) { best = id; bestAt = at; }
            }
            Consider(_me, Time.unscaledTime - Time.timeSinceLevelLoad);
            foreach (var (id, at) in _others) Consider(id, at);
            if (best == 0) best = _me;
            MapController = best;
            if (best != _loggedController || SceneManager.GetActiveScene().handle != _loggedControllerScene)
            {
                _loggedController = best; _loggedControllerScene = SceneManager.GetActiveScene().handle;
                Plugin.Log.LogInfo($"Map {HomeMaps.Current}: monsters/villagers controlled by " +
                                   (best == _me ? "us" : s.NameOf(new Steamworks.CSteamID(best))) + $" (players here: {_others.Count + 1}).");
            }
        }

        private static ulong _loggedController;
        private static int _loggedControllerScene = -1;

        // ---- verbose: what is sent / shown, logged whenever the set of kinds changes (at most every 5 s)
        private static string _lastSentSig = "", _lastShownSig = "";
        private static float _nextSigLog;

        internal static string KindsOf(IEnumerable<string> keys)
        {
            var c = new SortedDictionary<string, int>();
            foreach (var k in keys) { c.TryGetValue(k ?? "?", out int n); c[k ?? "?"] = n + 1; }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in c) sb.Append(kv.Key).Append(kv.Value > 1 ? "x" + kv.Value : "").Append(' ');
            return sb.Length == 0 ? "(none)" : sb.ToString().TrimEnd();
        }

        private static void LogSet(ref string last, string what)
        {
            if (what == last || Time.unscaledTime < _nextSigLog) return;
            last = what; _nextSigLog = Time.unscaledTime + 5f;
            Plugin.Log.LogInfo(what);
        }

        /// <summary>We are standing in a map with someone who controls its monsters: show theirs.</summary>
        public static bool PuppetMode => MapController != 0 && MapController != _me;

        /// <summary>We control this map's monsters for the other players standing here.</summary>
        private static bool HostMode => MapController != 0 && MapController == _me;

        private ulong _puppetsFrom;

        /// <summary>Which NPCs count as monsters (shared); townsfolk, pets and followers stay local.</summary>
        internal static bool IsCreature(NPCCharacter n)
        {
            if (n == null || n.IsPlayer || n.IsPlayerTeam || n.IsPet) return false;
            if (BoxingRings.IsCalmForm(n)) return false; // the worn-out boxer: each machine its own, nobody fights him
            // someone's helper / pet / follower shown here, or a stayer kept here: never one of the map's monsters
            if (n.GetComponent<LiveTarget>() != null || n.GetComponent<StayCopy>() != null || n.transform.root.name.StartsWith("SanthaiCoop")) return false;
            var ai = n.GetComponent<AIController>();
            if (ai == null || ai.IsFollowerNPC) return false;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (p != null && n.Team == p.Team) return false;
            // Wild monsters are tagged "Enemy" / team 4 (rabbits, snails, ...); villagers and travellers stay local.
            return n.tag == "Enemy" || n.Team == 4;
        }

        private static string KeyOf(GameObject go) => go.name.Replace("(Clone)", "").Trim();

        /// <summary>
        /// Which kind of monster this is, the same on every machine: the game's NPCKey (BUG, SNAIL, RABBIT...).
        /// Object names differ per machine (Bug1 here, Bug10 there), so they can't be used to match.
        /// </summary>
        private static string TemplateKey(NPCCharacter n) =>
            n != null && !string.IsNullOrEmpty(n.NPCKey) ? n.NPCKey : KeyOf(n.gameObject);

        private void Update()
        {
            long t0 = Perf.T();
            try { UpdateTimed(); } finally { Perf.Add("MonsterSync", t0); }
        }

        private void UpdateTimed()
        {
            Watchdog.Step = "MonsterSync";
            if (CoopFlow.LocalInWorld && !Santhai.IsLoadingScene && Time.timeSinceLevelLoad > 3f) DumpOnce();
            UpdateController();
            if (_puppetsFrom != MapController && _puppets.Count > 0)
            {
                // The controller left and it's now us (or we're alone): keep its monsters, same HP and place.
                if (MapController == 0 || MapController == _me) PromotePuppets();
                // Another player took over: they number monsters differently, start over from their list.
                else ClearPuppets();
            }
            else if (_puppetsFrom != MapController && _puppetsFrom != 0 && _puppetsFrom != _me && (MapController == 0 || MapController == _me)
                     && _templates.Count > 0 && BoxingRings.IsRing(SceneManager.GetActiveScene().name))
            {
                // A boxing match was someone else's and its opponent is down: now it's ours, so ours steps into the ring.
                RingOpponentBack(null);
            }
            _puppetsFrom = MapController;
            PlayerProxies.Tick(HostMode);
            if (HostMode) TickHost();
            else if (_byNetId.Count > 0) { _byNetId.Clear(); _netIdByInstance.Clear(); _remoteKiller.Clear(); _hitters.Clear(); }

            if (PuppetMode) TickPuppets();
            else if (_puppets.Count > 0) ClearPuppets();
        }

        // ================================================================== host

        private readonly List<NPCCharacter> _creatures = new List<NPCCharacter>();
        private float _nextCreatureScan;
        private int _creatureScene = -1;

        private void TickHost()
        {
            if (Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + SendInterval;
            DumpOnce();

            // the creatures here, looked up again every half second (every send, 30x a second, cost a lot)
            if (Time.unscaledTime >= _nextCreatureScan || _creatureScene != SceneManager.GetActiveScene().handle)
            {
                _nextCreatureScan = Time.unscaledTime + 0.5f;
                _creatureScene = SceneManager.GetActiveScene().handle;
                _creatures.Clear();
                foreach (var c in FindObjectsOfType<NPCCharacter>()) if (c != null && IsCreature(c)) _creatures.Add(c);
            }
            var list = new List<(int id, NPCCharacter npc)>();
            foreach (var npc in _creatures)
            {
                if (npc == null || !npc.gameObject.activeInHierarchy || !npc.IsAlive) continue;
                int inst = npc.GetInstanceID();
                if (!_netIdByInstance.TryGetValue(inst, out int id))
                {
                    id = _nextNetId++;
                    _netIdByInstance[inst] = id;
                }
                _byNetId[id] = npc;
                list.Add((id, npc));
            }

            string scene = HomeMaps.Current;
            var s = CoopSession.Instance;
            var sentKeys = new List<string>();
            foreach (var (_, npc) in list) sentKeys.Add(TemplateKey(npc));
            LogSet(ref _lastSentSig, $"Sending monsters in {scene}: {KindsOf(sentKeys)}");
            for (int start = 0; start < list.Count || start == 0; start += PerMessage)
            {
                int n = Mathf.Min(PerMessage, list.Count - start);
                using var w = Protocol.BeginOwned(MsgType.MonsterState, _me, out var ms);
                w.Write(scene);
                w.Write((byte)n);
                for (int i = start; i < start + n; i++)
                {
                    var (id, npc) = list[i];
                    var t = npc.transform;
                    w.Write(id);
                    w.Write(TemplateKey(npc));
                    w.Write(t.position.x); w.Write(t.position.y); w.Write(t.position.z);
                    NpcPose.Write(w, npc);
                    var anim = npc.animator;
                    if (anim != null && anim.isActiveAndEnabled && anim.layerCount > 0)
                    {
                        var info = anim.GetCurrentAnimatorStateInfo(0);
                        w.Write(info.fullPathHash);
                        w.Write(info.normalizedTime % 1f);
                    }
                    else { w.Write(0); w.Write(0f); }
                    w.Write(npc.HealthPoint);
                    w.Write(npc.HealthPointMax);
                }
                w.Flush();
                s.SendOwned(ms.ToArray(), reliable: false);
                if (list.Count == 0) break;
            }
        }

        /// <summary>Host: a friend hit monster <paramref name="netId"/> for <paramref name="amount"/> HP.</summary>
        internal void OnRemoteHit(ulong from, byte[] data)
        {
            if (!HostMode) return;
            using var r = Protocol.OpenPayload(data);
            if (r.ReadUInt64() != _me) return;                        // meant for another map's controller
            if (r.ReadString() != HomeMaps.Current) return;
            int netId = r.ReadInt32();
            float amount = r.ReadSingle();
            int critLevel = r.BaseStream.Position < r.BaseStream.Length ? r.ReadInt32() : 0;
            bool shown = r.BaseStream.Position < r.BaseStream.Length ? r.ReadBoolean() : true;
            var force = r.BaseStream.Position + 12 <= r.BaseStream.Length ? new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) : Vector3.zero;
            if (!_byNetId.TryGetValue(netId, out var npc) || npc == null || !npc.IsAlive || amount <= 0f) return;

            AddHitter(netId, from);
            float before = npc.HealthPoint;
            float after = before - amount;
            if (after < 1f) after = 0f; // a sliver of HP left = dead (the game shows whole numbers anyway)
            if (after <= 0f) _remoteKiller[netId] = from; // must be known before the game hands out loot
            if (_remoteHitLogs++ < 10)
                Plugin.Log.LogInfo($"{CoopSession.Instance?.NameOf(new Steamworks.CSteamID(from))} hit {TemplateKey(npc)} for {amount:0} ({before:0} -> {Mathf.Max(after, 0f):0})");
            try
            {
                // Through the game's own damage code: hit animation, damage number, the monster turns to fight, and its
                // "recently hit" timers start (otherwise it heals straight back). Then set the exact HP the hitter dealt.
                var pkg = new DamagePackage { Damage = amount, MinimumDamage = amount, PureDamage = true, ActionAfterHit = shown, Team = -1, LevelDamage = critLevel, Force = force };
                RemoteHitFrom = from; // the hit effect we pass on is theirs
                try { npc.ApplyDamage(pkg); } finally { RemoteHitFrom = 0; }
                // It fights back against whoever hit it (their stand-in here), not us.
                var proxy = PlayerProxies.ProxyOf(from);
                var ai = npc != null ? npc.GetComponent<AIController>() : null;
                if (proxy != null && ai != null && npc.IsAlive) ai.ApplyTarget(proxy);
                if (npc != null && npc.IsAlive)
                {
                    npc.HealthPoint = after;
                    if (after <= 0f) { npc.LastHit = null; npc.OnHPChange(); }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Remote hit on {npc.name} failed: {e.Message}"); }
        }
        private int _remoteHitLogs;

        /// <summary>Set while a friend's hit is being applied to one of our monsters.</summary>
        internal static ulong RemoteHitFrom;

        /// <summary>The killing blow's effect goes out after the death: remember who just died (controller: instance -> net id;
        /// others: net id -> our copy).</summary>
        private readonly Dictionary<int, int> _justDied = new Dictionary<int, int>();
        private readonly Dictionary<int, NPCCharacter> _deadCopies = new Dictionary<int, NPCCharacter>();

        internal NPCCharacter CopyForFx(int netId) =>
            PuppetNpc(netId) ?? (_deadCopies.TryGetValue(netId, out var n) && n != null ? n : null);

        /// <summary>Controller: one of our shared monsters just took a hit: the others in this map see it too.</summary>
        internal void OnControllerDamaged(NPCCharacter npc, float lost, DamagePackage dm)
        {
            if (!HostMode || npc == null) return;
            if (!_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int netId) && !_justDied.TryGetValue(npc.GetInstanceID(), out netId)) return;
            FxSync.SendMonsterHit(netId, lost, dm != null && dm.LevelDamage > 0, RemoteHitFrom != 0 ? RemoteHitFrom : _me, dm == null || dm.ActionAfterHit);
        }

        // ---- attacks: the moment a monster strikes, its copies on the others' screens strike too

        /// <summary>Controller: one of our shared monsters just attacked.</summary>
        internal void OnLocalAttack(NPCCharacter npc)
        {
            if (!HostMode || npc == null || !_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int netId)) return;
            var s = CoopSession.Instance;
            if (s == null) return;
            using var w = Protocol.BeginOwned(MsgType.MonsterAct, _me, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(netId);
            w.Write(npc.ActionType);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>Not the controller: "Swap" took our copy of a monster away - the controller does it to the real one.</summary>
        internal static void AskWarp(MonsterPuppet puppet)
        {
            var s = CoopSession.Instance;
            if (s == null || !PuppetMode || puppet == null) return;
            using var w = Protocol.BeginOwned(MsgType.MonsterWarp, s.Me.m_SteamID, out var ms);
            w.Write(MapController); w.Write(HomeMaps.Current); w.Write(puppet.NetId);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Instance?._noRemake.Add(puppet.NetId);
            Plugin.Log.LogInfo($"Swap on the controller's monster #{puppet.NetId}: asked the controller to move it.");
        }

        private readonly HashSet<int> _noRemake = new HashSet<int>();

        internal void OnWarpRequest(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if (r.ReadUInt64() != _me || r.ReadString() != HomeMaps.Current || !HostMode) return;
                int netId = r.ReadInt32();
                if (!_byNetId.TryGetValue(netId, out var npc) || npc == null) return;
                npc.LastHit = null;
                npc.SendMessageUpwards("WarpThis", SendMessageOptions.DontRequireReceiver);
                if (npc != null) Destroy(npc.gameObject);
                Plugin.Log.LogInfo($"Swap by {CoopSession.Instance?.NameOf(new Steamworks.CSteamID(from))}: monster #{netId} moved away.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Swap: {e.Message}"); }
        }

        /// <summary>Puppet: the controller's monster attacked - our copy plays the same attack (and its sound).</summary>
        internal void OnMonsterAct(ulong owner, byte[] data)
        {
            if (!PuppetMode || owner != MapController) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                if (r.ReadString() != HomeMaps.Current) return;
                int netId = r.ReadInt32(), type = r.ReadInt32();
                var npc = PuppetNpc(netId);
                if (npc == null) return;
                var anim = npc.animator;
                if (anim != null && anim.isActiveAndEnabled)
                {
                    anim.SetInteger("ActionType", type);
                    anim.SetTrigger("Action");
                    // A trigger nothing takes stays set, and the copy keeps jumping into the attack between the
                    // controller's poses (shaking until the map is entered again): take it back shortly.
                    if (_puppets.TryGetValue(netId, out var pp)) pp.ActUntil = Time.unscaledTime + 0.3f;
                }
                if (npc.AttackSound != null && npc.AttackSound.Length > 0 && npc.CanPlayAttackSound)
                {
                    var clip = npc.AttackSound[Random.Range(0, npc.AttackSound.Length)];
                    if (clip != null) Santhai.Play3DSound(clip, npc.transform.position, Santhai.SFXVolume, 10);
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster attack: {e.Message}"); }
        }

        private void AddHitter(int netId, ulong who)
        {
            if (!_hitters.TryGetValue(netId, out var set)) _hitters[netId] = set = new HashSet<ulong>();
            set.Add(who);
        }

        /// <summary>Host: our own player (or our pet/ally) damaged a tracked monster.</summary>
        internal void OnHostLocalHit(NPCCharacter npc)
        {
            if (!HostMode || npc == null) return;
            if (_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int id)) AddHitter(id, _me);
        }

        /// <summary>
        /// Any machine, a shared monster's OnDead: the game would give all EXP to the last hitter. Instead everyone who hit
        /// it gets the same EXP (each on their own machine); returns true if the game's own EXP should be suppressed.
        /// </summary>
        internal bool OnSharedMonsterDead(NPCCharacter npc)
        {
            if (npc == null) return false;
            if (npc.GetComponent<MonsterPuppet>() != null)
            {
                if (!ApplyingDeath) return false;
                if (_deathRewardsMe) GrantKillRewards(npc);
                return true;
            }
            if (!HostMode || !_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int id)) return false;
            ulong me = CoopSession.Instance.Me.m_SteamID;
            bool hostHit = _hitters.TryGetValue(id, out var set) ? set.Contains(me) : true;
            if (hostHit) GrantKillRewards(npc);
            return true;
        }

        /// <summary>Same EXP the game gives the killer (NPCCharacter.OnDead), for our local player.</summary>
        private static void GrantKillRewards(NPCCharacter npc)
        {
            var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (player == null) return;
            float num = player.IsMelee ? 1f : 0.5f;
            player.SendMessageUpwards("KilledMe", npc, SendMessageOptions.DontRequireReceiver);
            player.SendMessage("ApplyEXP", npc.EXPGive * num, SendMessageOptions.DontRequireReceiver);
            player.SendMessage("ApplyJobEXP", npc.JobEXPGive * num, SendMessageOptions.DontRequireReceiver);
            if (Santhai.GameMode > 0)
            {
                float bonus = Santhai.GameMode > 1 && npc.EXPGivePercent > 0f ? 0.005f : 0f;
                player.SendMessage("ApplyEXPPercent", npc.EXPGivePercent + bonus, SendMessageOptions.DontRequireReceiver);
                player.SendMessage("ApplyJobEXPPercent", npc.JobEXPGivePercent + bonus, SendMessageOptions.DontRequireReceiver);
            }
        }

        /// <summary>Host: one of our tracked monsters is dying (from any cause). Tell everyone who killed it.</summary>
        internal void OnHostMonsterDying(DamageManager dm)
        {
            if (!HostMode || !(dm is NPCCharacter npc)) return;
            if (!_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int netId)) return;
            var s = CoopSession.Instance;
            ulong killer = _remoteKiller.TryGetValue(netId, out var k) ? k : s.Me.m_SteamID;

            using var w = Protocol.BeginOwned(MsgType.MonsterDeath, _me, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(netId);
            w.Write(killer);
            var hitters = _hitters.TryGetValue(netId, out var hs) ? hs : new HashSet<ulong> { killer };
            hitters.Add(killer);
            w.Write((byte)Mathf.Min(hitters.Count, 255));
            foreach (var h in hitters) w.Write(h);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);

            _byNetId.Remove(netId);
            _netIdByInstance.Remove(npc.GetInstanceID());
            if (_justDied.Count > 50) _justDied.Clear();
            _justDied[npc.GetInstanceID()] = netId;
            _hitters.Remove(netId);
        }

        /// <summary>
        /// Loot of a shared monster: only the killer's machine gets it, straight into the bag.
        /// Returns false to skip the drop here; sets <paramref name="direct"/> when it should go into the bag.
        /// </summary>
        internal bool LootDecision(NPCCharacter npc, out bool direct)
        {
            direct = false;
            if (npc == null) return true;
            if (npc.GetComponent<MonsterPuppet>() != null)
            {
                direct = ApplyingDeath && DeathIsMine;
                return direct;
            }
            if (!HostMode || !_netIdByInstance.TryGetValue(npc.GetInstanceID(), out int id)) return true;
            if (_remoteKiller.ContainsKey(id)) return false;
            direct = true;
            return true;
        }

        // ================================================================== friend

        internal void OnAuthorityMessage(ulong owner, byte[] data)
        {
            if (!PuppetMode || owner != MapController) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString();
                if (scene != HomeMaps.Current) return;
                switch ((MsgType)data[0])
                {
                    case MsgType.MonsterState: ReadStates(r); break;
                    case MsgType.MonsterDeath: ReadDeath(r); break;
                    case MsgType.MonsterFx: FxSync.ReadMonsterHit(r, CopyForFx); break;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Bad monster message: {e.Message}"); }
        }

        private void ReadStates(BinaryReader r)
        {
            int n = r.ReadByte();
            for (int i = 0; i < n; i++)
            {
                int id = r.ReadInt32();
                string key = r.ReadString();
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                NpcPose.Read(r, out int face, out float speed);
                int hash = r.ReadInt32();
                float time = r.ReadSingle();
                float hp = r.ReadSingle(), hpMax = r.ReadSingle();

                if ((!_puppets.TryGetValue(id, out var p) || p.Npc == null) && _noRemake.Contains(id)) continue; // swapped away: the controller removes it
                if (!_puppets.TryGetValue(id, out p) || p.Npc == null)
                {
                    if (p != null && _lostLogs++ < 20)
                        Plugin.Log.LogWarning($"Copy of host monster '{p.Key}' was removed by the game itself; making a new one.");
                    p = CreatePuppet(id, key, pos);
                    if (p == null) continue;
                    _puppets[id] = p;
                }
                if (face != 0 && p.Face != 0 && face != p.Face) p.Flips++;
                if (hash != 0 && hash != p.StateHash) p.States++;
                if (Time.unscaledTime - p.CountFrom > 3f)
                {
                    if (!p.Warned && (p.Flips >= 8 || p.States >= 15))
                    {
                        p.Warned = true;
                        Plugin.Log.LogWarning($"Copy of '{p.Key}' may be shaking: in 3 s the controller turned it {p.Flips}x, changed its pose {p.States}x (now {hash}).");
                    }
                    p.Flips = 0; p.States = 0; p.CountFrom = Time.unscaledTime;
                }
                p.Target = pos;
                p.Face = face;
                p.Speed = speed;
                p.LastSeen = Time.unscaledTime;
                p.Hp = hp; p.HpMax = hpMax;
                if (p.Anim != null && hash != 0 && hash != p.StateHash && p.Anim.isActiveAndEnabled)
                {
                    // The controller's monster can flick between two poses every frame (a transition): following each
                    // flick restarted the animation 20 times a second (shaking). Take a pose once it stays.
                    if (hash != p.Pending) { p.Pending = hash; p.PendingSeen = 1; }
                    else p.PendingSeen++;
                    if (p.PendingSeen >= 2)
                    {
                        p.StateHash = hash;
                        if (p.Anim.HasState(0, hash) && p.Anim.GetCurrentAnimatorStateInfo(0).fullPathHash != hash) p.Anim.Play(hash, 0, time);
                    }
                }
                else p.Pending = 0;
            }
        }

        private void ReadDeath(BinaryReader r)
        {
            int id = r.ReadInt32();
            ulong killer = r.ReadUInt64();
            var s = CoopSession.Instance;
            bool rewardMe = false;
            int nh = r.ReadByte();
            for (int i = 0; i < nh; i++) if (r.ReadUInt64() == s.Me.m_SteamID) rewardMe = true;
            if (!_puppets.TryGetValue(id, out var p) || p.Npc == null) return;
            _puppets.Remove(id);
            if (_deadCopies.Count > 50) _deadCopies.Clear();
            _deadCopies[id] = p.Npc;
            bool mine = killer == s.Me.m_SteamID;
            var npc = p.Npc;
            npc.LastHit = null; // EXP is handed out by OnSharedMonsterDead
            ApplyingDeath = true;
            DeathIsMine = mine;
            _deathRewardsMe = rewardMe;
            try
            {
                npc.IsAlive = true;
                npc.HealthPoint = 0f;
                npc.OnHPChange();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Puppet death failed: {e.Message}"); Destroy(npc.gameObject); }
            finally { ApplyingDeath = false; DeathIsMine = false; _deathRewardsMe = false; }
        }

        private Puppet CreatePuppet(int id, string key, Vector3 pos)
        {
            // A monster that lives in this map first (it is fully set up and shows), the game's own prefab otherwise.
            CollectTemplates();
            if ((!_templates.TryGetValue(key, out var template) || template == null) && (template = GameTemplates.Find(key)) != null)
                _templates[key] = template;
            if (template == null)
            {
                if (_missingLogged.Add(key)) Plugin.Log.LogWarning($"Monster '{key}' from the host has no match in this map; not shown.");
                return null;
            }
            // Build the copy switched off so none of its game scripts start before it is made a puppet.
            if (_holder == null) { _holder = new GameObject("SanthaiCoop.PuppetHolder"); _holder.SetActive(false); }
            var go = Instantiate(template, pos, template.transform.rotation, _holder.transform);
            go.name = key + " (co-op)";
            var npc = go.GetComponent<NPCCharacter>();
            if (npc == null) { Destroy(go); return null; }
            go.AddComponent<MonsterPuppet>().NetId = id;
            var ai = go.GetComponent<AIController>();
            if (ai != null) ai.enabled = false;
            var body = go.GetComponent<Rigidbody2D>();
            if (body != null) { body.bodyType = RigidbodyType2D.Kinematic; body.velocity = Vector2.zero; }
            go.SetActive(true);
            go.transform.SetParent(null, true);
            SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
            go.transform.position = pos;
            npc.IsAlive = true;
            if (!template.scene.IsValid()) GameTemplates.ReplaySpawnStart(go, key);
            GameTemplates.FixSize(go, key);
            _created++;
            if (_createdKeys.Add(key)) Plugin.Log.LogInfo($"Showing host monster '{key}' (from {(template.scene.IsValid() ? "this map" : "game data")}).");
            return new Puppet { NetId = id, Key = key, Npc = npc, Anim = npc.animator, Body = body, Target = pos, LastSeen = Time.unscaledTime };
        }

        private readonly HashSet<string> _missingLogged = new HashSet<string>();
        private readonly HashSet<string> _createdKeys = new HashSet<string>();
        private GameObject _holder;
        private int _created, _timeoutLogs, _lostLogs;
        /// <summary>For the F8 window: monsters shown from the host right now.</summary>
        public int PuppetCount => _puppets.Count;

        /// <summary>Monster prefabs this map's spawners use, plus our own (switched-off) copies of hand-placed monsters.</summary>
        /// <summary>
        /// Boxing ring, our turn now (our quest still needs the fight): our own opponent, kept switched off while the
        /// match was someone else's, steps back in. Only the real opponent, never the worn-out pilot.
        /// </summary>
        private void RingOpponentBack(HashSet<string> aliveKeys)
        {
            string scene = SceneManager.GetActiveScene().name;
            string key = BoxingRings.OpponentOf(scene);
            if (key == null || (BoxingRings.OurNeeds() & BoxingRings.BitOf(scene)) == 0)
            {
                Plugin.Log.LogInfo($"Ring {scene}: the map is ours now, but we have no match to fight here (no opponent of ours brought back).");
                return;
            }
            if (aliveKeys != null && aliveKeys.Contains(key)) return;
            if (!_templates.TryGetValue(key, out var t) || t == null || !t.scene.IsValid())
            {
                Plugin.Log.LogInfo($"Ring {scene}: our turn, but our own {key} wasn't kept here.");
                return;
            }
            var n = t.GetComponent<NPCCharacter>();
            if (n == null || BoxingRings.IsCalmForm(n)) return;
            _templates.Remove(key);
            _putAway.Remove(t.GetInstanceID());
            t.SetActive(true);
            BoxingRings.OpponentBack(n);
            Plugin.Log.LogInfo($"Ring {scene}: our turn - our own {key} is back (hp {n.HealthPoint:0}/{n.HealthPointMax:0}).");
        }

        private void CollectTemplates()
        {
            foreach (var sp in Resources.FindObjectsOfTypeAll<Spawner>())
            {
                if (sp == null || sp.Spawn == null || !sp.gameObject.scene.IsValid()) continue;
                foreach (var prefab in sp.Spawn)
                {
                    var n = prefab != null ? prefab.GetComponent<NPCCharacter>() : null;
                    if (n != null && !BoxingRings.IsCalmForm(n) && !_templates.ContainsKey(TemplateKey(n))) _templates[TemplateKey(n)] = prefab;
                }
            }
            // Anything else the game has loaded (hidden/dead monsters of this map, prefabs other maps reference).
            // Copies of monsters that already lived in this map look right; prefer them over raw prefabs.
            foreach (var n in Resources.FindObjectsOfTypeAll<NPCCharacter>())
            {
                if (n == null || n.GetComponent<MonsterPuppet>() != null) continue;
                if (BoxingRings.IsCalmForm(n)) continue; // the worn-out pilot is not what a living one looks like
                string k = TemplateKey(n);
                bool inScene = n.gameObject.scene.IsValid();
                if (!_templates.TryGetValue(k, out var have) || have == null || (inScene && !have.scene.IsValid()))
                    _templates[k] = n.gameObject;
            }
        }

        private void TickPuppets()
        {
            DumpOnce();
            // Our own monsters in this map would be a second, unshared set: switch them off (kept as templates).
            if (Time.unscaledTime >= _nextLocalSweep)
            {
                _nextLocalSweep = Time.unscaledTime + 0.5f;
                foreach (var npc in FindObjectsOfType<NPCCharacter>())
                {
                    if (npc.GetComponent<MonsterPuppet>() != null || !IsCreature(npc)) continue;
                    string key = TemplateKey(npc);
                    if (!_templates.TryGetValue(key, out var have) || have == null || !have.scene.IsValid() || have == npc.gameObject)
                    {
                        npc.gameObject.SetActive(false);
                        if (have == npc.gameObject && _putAway.Contains(npc.gameObject.GetInstanceID()))
                        {
                            // The game's own script switches it back on (a fight that starts with a quest shows its boss
                            // every frame): keep a switched-off copy to copy from, and let the original go - else it
                            // stays on screen as a second one, unshared.
                            var copy = Instantiate(npc.gameObject, npc.transform.position, npc.transform.rotation);
                            copy.name = npc.gameObject.name;
                            _templates[key] = copy;
                            _putAway.Add(copy.GetInstanceID());
                            Destroy(npc.gameObject);
                            Plugin.Log.LogInfo($"Our own '{key}' in {HomeMaps.Current} was switched back on by the game: replaced by a switched-off copy (the map's controller's one is the one shown).");
                            continue;
                        }
                        _templates[key] = npc.gameObject;
                        _putAway.Add(npc.gameObject.GetInstanceID());
                    }
                    else Destroy(npc.gameObject);
                }
            }

            var shownKeys = new List<string>();
            foreach (var p0 in _puppets.Values) if (p0 != null && p0.Npc != null) shownKeys.Add(p0.Key);
            LogSet(ref _lastShownSig, $"Showing monsters from the map's controller: {KindsOf(shownKeys)}" +
                                      (_missingLogged.Count > 0 ? " | can't show: " + string.Join(" ", _missingLogged) : ""));

            float k = 1f - Mathf.Exp(-15f * Time.deltaTime);
            List<int> gone = null;
            foreach (var kv in _puppets)
            {
                var p = kv.Value;
                if (p.Npc == null)
                {
                    if (_lostLogs++ < 20) Plugin.Log.LogWarning($"Copy of host monster '{p.Key}' was removed by the game itself.");
                    (gone ??= new List<int>()).Add(kv.Key);
                    continue;
                }
                if (Time.unscaledTime - p.LastSeen > PuppetTimeout)
                {
                    if (_timeoutLogs++ < 20) Plugin.Log.LogInfo($"Host monster {p.Npc.name} no longer reported by the host; removed here.");
                    Destroy(p.Npc.gameObject);
                    (gone ??= new List<int>()).Add(kv.Key);
                    continue;
                }
                var t = p.Npc.transform;
                t.position = Vector3.Distance(t.position, p.Target) > 6f ? p.Target : Vector3.Lerp(t.position, p.Target, k);
                if (p.Body != null) { p.Body.position = t.position; p.Body.velocity = Vector2.zero; }
                NpcPose.Apply(p.Npc, p.Face, p.Speed);
                if (p.ActUntil > 0f && Time.unscaledTime > p.ActUntil)
                {
                    p.ActUntil = 0f;
                    if (p.Anim != null && p.Anim.isActiveAndEnabled) p.Anim.ResetTrigger("Action");
                }
                p.Npc.HealthPointMax = p.HpMax;
                p.Npc.HealthPoint = Mathf.Max(p.Hp, 0.01f);
            }
            if (gone != null) foreach (var id in gone) _puppets.Remove(id);
        }

        /// <summary>Controller: the network id of one of our monsters (0 if not shared).</summary>
        internal int NetIdOf(CharacterSystem c) =>
            c is NPCCharacter npc && _netIdByInstance.TryGetValue(npc.GetInstanceID(), out int id) ? id : 0;

        /// <summary>Our copy of the controller's monster <paramref name="netId"/>, if shown.</summary>
        /// <summary>Controller: the net id of a monster that is dying right now (its entry may be gone already).</summary>
        internal int DeathNetId(NPCCharacter npc)
        {
            if (npc == null) return 0;
            int key = npc.GetInstanceID();
            if (_netIdByInstance.TryGetValue(key, out int id)) return id;
            return _justDied.TryGetValue(key, out id) ? id : 0;
        }

        /// <summary>Controller: our shared monster <paramref name="netId"/> (null if none).</summary>
        internal NPCCharacter ControlledNpc(int netId) => HostMode && _byNetId.TryGetValue(netId, out var n) && n != null ? n : null;

        internal NPCCharacter PuppetNpc(int netId) =>
            _puppets.TryGetValue(netId, out var p) && p.Npc != null ? p.Npc : null;

        private struct CorpseRule { public Vector3 Pos; public float Until; public bool Allow, Direct; }
        private readonly List<CorpseRule> _corpses = new List<CorpseRule>();

        /// <summary>A shared monster is dying here: remember who may take its corpse's loot.</summary>
        internal void RememberCorpseLoot(NPCCharacter npc)
        {
            if (BossGate.IsLocalTarget(npc))
            {
                // the one who broke it gets what its remains drop, as the game gives it; ours broken for them drops nothing
                if (BossGate.BreakingForOthers)
                    _corpses.Add(new CorpseRule { Pos = npc.transform.position, Until = Time.unscaledTime + 3f, Allow = false, Direct = false });
                return;
            }
            bool shared = npc.GetComponent<MonsterPuppet>() != null || (HostMode && _netIdByInstance.ContainsKey(npc.GetInstanceID()));
            if (!shared) return;
            bool allow = LootDecision(npc, out bool direct);
            _corpses.Add(new CorpseRule { Pos = npc.transform.position, Until = Time.unscaledTime + 3f, Allow = allow, Direct = direct });
        }

        /// <summary>A corpse is dropping loot at <paramref name="pos"/>: false if it isn't from a shared monster.</summary>
        internal bool CorpseLoot(Vector3 pos, out bool direct)
        {
            direct = false;
            _corpses.RemoveAll(c => c.Until < Time.unscaledTime);
            for (int i = 0; i < _corpses.Count; i++)
            {
                if (Vector2.Distance(_corpses[i].Pos, pos) > 4f) continue;
                var c = _corpses[i];
                _corpses.RemoveAt(i);
                direct = c.Allow && c.Direct;
                return true;
            }
            return false;
        }

        /// <summary>Copies become real monsters on this machine (AI and physics back on), so nothing vanishes.</summary>
        private void PromotePuppets()
        {
            int n = 0;
            foreach (var p in _puppets.Values)
            {
                if (p.Npc == null) continue;
                var go = p.Npc.gameObject;
                var marker = go.GetComponent<MonsterPuppet>();
                if (marker != null) DestroyImmediate(marker);
                var ai = go.GetComponent<AIController>();
                if (ai != null) ai.enabled = true;
                if (p.Body != null) p.Body.bodyType = RigidbodyType2D.Dynamic;
                NpcPose.Release(p.Npc);
                p.Npc.HealthPointMax = p.HpMax;
                p.Npc.HealthPoint = Mathf.Max(p.Hp, 1f);
                p.Npc.IsAlive = true;
                RegisterWithSpawner(p.Npc);
                n++;
            }
            // In a boxing ring the opponent that went down was someone else's match: ours steps in now.
            if (BoxingRings.IsRing(SceneManager.GetActiveScene().name))
            {
                var alive = new HashSet<string>();
                foreach (var p in _puppets.Values) if (p.Npc != null && p.Npc.IsAlive) alive.Add(p.Key);
                RingOpponentBack(alive);
            }
            _puppets.Clear();
            // Our own switched-off monsters stay off: the taken-over ones replace them.
            _templates.Clear(); _putAway.Clear();
            if (n > 0) Plugin.Log.LogInfo($"Took over {n} monster(s) in this map (same HP and place).");
        }

        /// <summary>Counts a taken-over monster in the nearest spawner of its kind (else it would spawn extra ones).</summary>
        private static void RegisterWithSpawner(NPCCharacter npc)
        {
            Spawner best = null;
            float bestD = float.MaxValue;
            string key = TemplateKey(npc);
            foreach (var sp in FindObjectsOfType<Spawner>())
            {
                if (sp.Spawn == null || sp.Spawnedalive == null) continue;
                bool kind = false;
                foreach (var prefab in sp.Spawn)
                {
                    var n = prefab != null ? prefab.GetComponent<NPCCharacter>() : null;
                    if (n != null && TemplateKey(n) == key) { kind = true; break; }
                }
                if (!kind) continue;
                float d = Vector2.Distance(sp.transform.position, npc.transform.position);
                if (d < bestD) { bestD = d; best = sp; }
            }
            if (best != null && !best.Spawnedalive.Contains(npc.gameObject)) best.Spawnedalive.Add(npc.gameObject);
        }

        private void ClearPuppets()
        {
            foreach (var p in _puppets.Values) if (p.Npc != null) Destroy(p.Npc.gameObject);
            _puppets.Clear();
            // Templates are our own switched-off monsters: bring them back.
            foreach (var t in _templates.Values)
                if (t != null && t.scene.IsValid() && t.GetComponent<NPCCharacter>() != null) t.SetActive(true);
            _templates.Clear(); _putAway.Clear();
        }

        /// <summary>Friend: we hit a puppet; the host applies it to the real monster.</summary>
        internal static void ReportHit(MonsterPuppet puppet, float amount, int critLevel = 0, bool shown = true, Vector3 force = default)
        {
            var s = CoopSession.Instance;
            if (s == null || !PuppetMode || amount <= 0f) return;
            using var w = Protocol.BeginOwned(MsgType.MonsterHit, s.Me.m_SteamID, out var ms);
            w.Write(MapController);
            w.Write(HomeMaps.Current);
            w.Write(puppet.NetId);
            w.Write(amount);
            w.Write(critLevel); // a critical hit shows as one for everyone
            w.Write(shown);     // the game shows a number / reaction for this hit (not for every helper's hit)
            w.Write(force.x); w.Write(force.y); w.Write(force.z); // its push, done to the real monster
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        // ================================================================== debug

        private bool _dumped;

        /// <summary>Once per map: which NPCs count as shared monsters (to check the filter).</summary>
        private void DumpOnce()
        {
            if (_dumped) return;
            _dumped = true;
            var sb = new StringBuilder($"NPCs in {HomeMaps.Current} (shared monster = *):\n");
            foreach (var n in FindObjectsOfType<NPCCharacter>())
                sb.Append(IsCreature(n) ? " * " : "   ").Append(KeyOf(n.gameObject))
                  .Append($" key={n.NPCKey} team={n.Team} tag={n.tag} pet={n.IsPet} hp={n.HealthPoint:0}/{n.HealthPointMax:0}\n");
            Plugin.Log.LogInfo(sb.ToString());
        }
    }

    /// <summary>Marks a friend-side copy of a host monster.</summary>
    internal class MonsterPuppet : MonoBehaviour
    {
        public int NetId;
    }

    [HarmonyPatch]
    internal static class MonsterPatches
    {
        // ---- friend: our hits on a puppet go to the host; a puppet only dies when the host says so.

        [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
        private static void BeforeDamage(DamageManager __instance, out float __state) => __state = __instance.HealthPoint;

        private static readonly AccessTools.FieldRef<NPCCharacter, float> AtkTime = AccessTools.FieldRefAccess<NPCCharacter, float>("atkTimeTmp");

        [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Attack))]
        private static void BeforeAttack(NPCCharacter __instance, out float __state) => __state = __instance != null ? AtkTime(__instance) : 0f;

        /// <summary>The game's monster struck (its attack timer restarted): the others' copies strike too.</summary>
        [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Attack))]
        private static void AfterAttack(NPCCharacter __instance, float __state)
        {
            try { if (__instance != null && AtkTime(__instance) != __state) MonsterSync.Instance?.OnLocalAttack(__instance); }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster attack report failed: {e.Message}"); }
        }

        [HarmonyPostfix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
        private static void AfterDamage(DamageManager __instance, DamagePackage dm, float __state)
        {
            try
            {
                float hpAfter = float.IsNaN(_unclampedHp) ? __instance.HealthPoint : _unclampedHp;
                _unclampedHp = float.NaN;
                float lost = __state - hpAfter; // full damage, even past 0 (the copy is held at 0.01)
                if (lost <= 0f) return;
                var puppet = __instance.GetComponent<MonsterPuppet>();
                if (puppet != null) { MonsterSync.ReportHit(puppet, lost, dm != null ? dm.LevelDamage : 0, dm == null || dm.ActionAfterHit, dm != null ? dm.Force : Vector3.zero); return; }
                if (__instance is NPCCharacter hitNpc) MonsterSync.Instance?.OnControllerDamaged(hitNpc, lost, dm);
                // Host: remember that we (or our pet/ally) hit it, for the EXP share.
                var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                if (__instance is NPCCharacter npc && dm != null && dm.Attacker != null && player != null &&
                    (dm.Attacker == player || dm.Attacker.Team == player.Team))
                    MonsterSync.Instance?.OnHostLocalHit(npc);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster hit report failed: {e.Message}"); }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.OnHPChange))]
        private static void BeforeHpChange(DamageManager __instance)
        {
            if (!MonsterSync.ApplyingDeath && __instance.HealthPoint <= 0f && __instance.GetComponent<MonsterPuppet>() != null)
            {
                _unclampedHp = __instance.HealthPoint; // the real damage still has to reach the controller
                __instance.HealthPoint = 0.01f;        // wait for the controller's word
            }
        }

        /// <summary>The puppet's HP just before it was held at 0.01 (NaN = not held this hit).</summary>
        private static float _unclampedHp = float.NaN;

        // ---- host: announce deaths (and who killed it)

        [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
        private static void BeforeDead(DamageManager __instance)
        {
            if (!__instance.IsAlive) return;
            // Its corpse may drop loot when it appears (DropOnStart): same rule as the monster's own loot.
            try { if (__instance is NPCCharacter npc) MonsterSync.Instance?.RememberCorpseLoot(npc); } catch { }
            try { MonsterSync.Instance?.OnHostMonsterDying(__instance); }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster death sync failed: {e.Message}"); }
        }

        // ---- EXP: everyone who hit a shared monster gets the same EXP (the game would give it all to the last hitter)

        [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.OnDead))]
        private static void BeforeNpcOnDead(NPCCharacter __instance)
        {
            try
            {
                if (MonsterSync.Instance != null && MonsterSync.Instance.OnSharedMonsterDead(__instance))
                    __instance.LastHit = null; // the game's own EXP hand-out is skipped
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Monster EXP share failed: {e.Message}"); }
        }

        // ---- loot only on the killer's machine, straight into the bag

        private static bool _extraBossDrop;
        private static int _shareItems;

        /// <summary>
        /// One more player's share of a boss's loot, on the ground: what it drops several of comes again, what it drops one
        /// of (a hat, a sword) stays one for the whole map - the killer's.
        /// </summary>
        private static int ExtraShare(DropOnDead d)
        {
            if (d == null || !d.IsEnable || d.ItemDrops == null || Santhai.itemManager == null) return 0;
            int items = 0;
            foreach (var e in d.ItemDrops)
            {
                if (e.Item == null || e.DropJustOne || e.ItemNumMax <= 1) continue;
                if (!(Random.Range(0, 100) <= e.DropRate * 101f)) continue;
                int n = e.ItemNumMax != e.ItemNumMin ? Random.Range(e.ItemNumMin, e.ItemNumMax) : e.ItemNumMax;
                for (int j = 0; j < n; j++)
                    Santhai.itemManager.DropItem(e.Item, 1, d.transform.position + d.DropOffset, true, true, d.ItemLifeTime, "",
                        new Vector2(Random.Range(-d.PopForce.x / 2f, d.PopForce.x / 2f), Random.Range(0f, d.PopForce.y / 2f)), !d.CanDirectlyPick, d.ToPlayer);
                items += n;
            }
            return items;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(DropOnDead), nameof(DropOnDead.DropItem))]
        private static bool BeforeDrop(DropOnDead __instance, out bool __state)
        {
            __state = false;
            if (_extraBossDrop) { MonsterSync.DirectLoot = false; _shareItems += ExtraShare(__instance); return false; } // a share for the others: on the ground
            var npc = __instance.GetComponentInParent<NPCCharacter>();
            if (npc == null || MonsterSync.Instance == null) return true;
            // a one-of-a-kind target broken here because it broke on someone else's screen: they dropped its loot
            if (BossGate.BreakingForOthers && BossGate.IsLocalTarget(npc)) return false;
            bool allow = MonsterSync.Instance.LootDecision(npc, out bool direct);
            MonsterSync.DirectLoot = allow && direct;
            __state = allow && CoopFlow.InSharedWorld;
            return allow;
        }

        /// <summary>
        /// A boss that drops its loot straight away (no corpse to carve): one share per player in the map - the
        /// killer's as the game gives it, the others' on the ground for them (they're shared ground items).
        /// </summary>
        [HarmonyPostfix, HarmonyPatch(typeof(DropOnDead), nameof(DropOnDead.DropItem))]
        private static void AfterDrop(DropOnDead __instance, bool __state)
        {
            MonsterSync.DirectLoot = false;
            if (!__state || _extraBossDrop) return;
            try
            {
                var npc = __instance.GetComponentInParent<NPCCharacter>();
                if (npc == null || CorpseSync.BossReason(npc) == null || PlayerSync.Instance == null) return;
                var others = new List<(ulong, float)>();
                PlayerSync.Instance.OthersInScene(HomeMaps.Current, others);
                if (others.Count == 0) return;
                _extraBossDrop = true; _shareItems = 0;
                try { for (int i = 0; i < others.Count; i++) __instance.DropItem(); }
                finally { _extraBossDrop = false; MonsterSync.DirectLoot = false; }
                Plugin.Log.LogInfo($"Boss {npc.NPCKey} dropped loot: {others.Count} more share(s) on the ground for the others here ({_shareItems} item(s); what it drops just one of stays one).");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Boss loot share: {e.Message}"); }
        }

        /// <summary>Loot a corpse drops when it appears: killer only, into the bag.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(DropOnStart), nameof(DropOnStart.DropItem))]
        private static bool BeforeCorpseDrop(DropOnStart __instance)
        {
            if (MonsterSync.Instance == null || !MonsterSync.Instance.CorpseLoot(__instance.transform.position, out bool direct)) return true;
            MonsterSync.DirectLoot = direct;
            return direct;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(DropOnStart), nameof(DropOnStart.DropItem))]
        private static void AfterCorpseDrop() => MonsterSync.DirectLoot = false;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem),
            typeof(ItemData), typeof(int), typeof(Vector3), typeof(bool), typeof(bool), typeof(float), typeof(string),
            typeof(Vector2), typeof(bool), typeof(bool), typeof(string), typeof(string))]
        private static bool BeforeItemDrop(ItemData item, int num, string additionData, ref ItemDrop __result)
        {
            if (!MonsterSync.DirectLoot || item == null) return true;
            try
            {
                var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                var inv = player != null ? player.GetComponent<CharacterInventory>() : null;
                if (inv == null || !inv.AddItemByItemDataTest(item, num, buy: false)) return true; // bag full: drop it
                inv.AddItemByItemData(item, num, additionData ?? "");
                __result = null;
                return false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Loot to bag failed, dropping instead: {e.Message}"); return true; }
        }

        // ---- friend: no local monster spawning in the host's world

        [HarmonyPrefix, HarmonyPatch(typeof(Spawner), nameof(Spawner.Spawning))]
        private static bool BeforeSpawn() => !MonsterSync.PuppetMode;
    }
}
