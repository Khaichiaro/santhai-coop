using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Phase 3: villagers (and other friendly NPCs placed in the map) walk the same way for everyone in a map.
    /// Same controller as monsters (whoever entered the map first; see <see cref="MonsterSync.MapController"/>).
    /// Villagers are NOT replaced by copies (dialogs, shops and quests point at the map's own objects): on the other
    /// machines each villager simply stops thinking for itself and follows the controller's position, facing and
    /// animation. They are matched by kind (NPCKey: the butcher, the guard...); several of the same kind (villagers)
    /// pair with the nearest one. Local villagers the controller doesn't have are hidden while following; villagers the
    /// controller has and we don't (wanderers its spawners made) are copied from the game's own villager prefabs.
    /// Talking to / using a villager holds it in place for everyone until nobody is using it any more.
    /// </summary>
    internal class VillagerSync : MonoBehaviour
    {
        private const float SendInterval = 0.2f;
        private float _nextSend;

        private class Follow
        {
            public NPCCharacter Npc;
            public AIController Ai;
            public Rigidbody2D Body;
            public RigidbodyType2D BodyType;
            public Vector3 Target;
            public int Face;
            public float Speed;
            public int Hash;
            public int Pending, PendingSeen; // a new pose only once it stays (the controller's may flick between two)
            public float LastSeen;
        }

        private readonly Dictionary<string, Follow> _following = new Dictionary<string, Follow>(); // controller id -> ours
        private readonly List<NPCCharacter> _local = new List<NPCCharacter>();
        private readonly HashSet<NPCCharacter> _hidden = new HashSet<NPCCharacter>();
        private readonly HashSet<NPCCharacter> _copies = new HashSet<NPCCharacter>();
        private GameObject _holder;
        private float _followSince;
        /// <summary>The map we last came into behind its controller, when, and ours kept out of sight until paired.</summary>
        private int _earlyScene = -1;
        private float _earlyAt;
        private readonly HashSet<NPCCharacter> _early = new HashSet<NPCCharacter>();
        private float _heardSince = -1f;

        /// <summary>Controller: the villagers we report (id -> ours).</summary>
        internal IEnumerable<KeyValuePair<string, NPCCharacter>> ControlledVillagers
        {
            get { foreach (var n in _local) if (n != null && n.gameObject.activeInHierarchy) yield return new KeyValuePair<string, NPCCharacter>(IdOf(n), n); }
        }
        internal NPCCharacter FollowedNpc(string id) => _following.TryGetValue(id, out var f) && f != null ? f.Npc : null;
        internal IEnumerable<NPCCharacter> FollowedNpcs { get { foreach (var f in _following.Values) if (f != null && f.Npc != null) yield return f.Npc; } }
        private int _indexedScene = -1;
        public static VillagerSync Instance { get; private set; }

        private void Awake() => Instance = this;

        /// <summary>Friendly NPCs that belong to the map (not monsters, pets or followers).</summary>
        private static bool IsVillager(NPCCharacter n) => NotVillager(n) == null;

        /// <summary>Why an NPC is not shared as a villager (null = it is one).</summary>
        private static string NotVillager(NPCCharacter n)
        {
            if (n == null || n.IsPlayer || string.IsNullOrEmpty(n.NPCKey)) return "not an npc";
            if (n.transform.root.name.StartsWith("SanthaiCoop")) return "a co-op copy";
            if (StaySync.IsStay(n)) return null; // a pet / follower left to stay in this map: the map's, like a villager
            if (IsOurFollowing(n)) return "our follower"; // (the dog, a spouse...: shown live by us, never hidden here)
            if (BoxingRings.IsCalmForm(n)) return "the worn-out boxer (each machine its own)";
            if (MonsterSync.IsCreature(n)) return "a monster";
            if (n.IsPet && n.Team != 0) return "a player's pet"; // map animals (chickens) are team 0
            var ai = n.GetComponent<AIController>();
            if (ai == null) return "no AI";
            // one Chef J / Chin in the world, with nobody now: the map's own one is everyone's, like a villager
            if (ai.IsFollowerNPC && SpouseShare.On(n.NPCKey) && ai.Leader == null) return null;
            if (ai.IsFollowerNPC) return "a follower";
            return n.tag == "NPC" || n.tag == "Interactable" ? null : "tag " + n.tag;
        }

        /// <summary>One that follows our player (on our followers list as following), not someone else's copy of it.</summary>
        private static bool IsOurFollowing(NPCCharacter n)
        {
            if (string.IsNullOrEmpty(n.UID) || n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null) return false;
            var ot = n.GetComponent<OwnerTag>();
            if (ot != null && CoopSession.Instance != null && ot.Owner != CoopSession.Instance.Me.m_SteamID) return false;
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null) return false;
            foreach (var f in nm.FollowerList)
                if (f != null && f.SceneStay == "Following" && f.UID == n.UID) return true;
            return false;
        }

        private readonly HashSet<string> _skipLogged = new HashSet<string>();

        /// <summary>Controller's id for a villager: its kind plus its object id there (stable for the session).</summary>
        private static string IdOf(NPCCharacter n)
        {
            // a pet / follower left to stay here: whose (so it is paired with the right one, and named)
            ulong owner = StaySync.StayOwner(n);
            if (owner == 0) return n.NPCKey + "#" + n.GetInstanceID();
            var c = n.GetComponent<StayCopy>();
            string uid = c != null ? c.Uid : string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID;
            return n.NPCKey + "#" + n.GetInstanceID() + "~" + uid + "@" + owner;
        }

        /// <summary>Which of the owner's animals / followers (their list's id) a stayer's id stands for.</summary>
        private static string UidOfId(string id)
        {
            int t = id.IndexOf('~'), at = id.LastIndexOf('@');
            return t > 0 && at > t ? id.Substring(t + 1, at - t - 1) : null;
        }

        private static ulong OwnerOfId(string id)
        {
            int at = id.LastIndexOf('@');
            return at > 0 && ulong.TryParse(id.Substring(at + 1), out var o) ? o : 0;
        }
        private static string KindOf(string id) { int i = id.IndexOf('#'); return i > 0 ? id.Substring(0, i) : id; }

        private float _nextIndex;

        /// <summary>Look at who is here again at once (one of ours was just left standing here: send it now).</summary>
        internal static void IndexSoon() { if (Instance != null) Instance._nextIndex = 0f; }

        private void Reindex()
        {
            var scene = SceneManager.GetActiveScene();
            bool newMap = scene.handle != _indexedScene;
            if (!newMap && Time.unscaledTime < _nextIndex) return;
            _nextIndex = Time.unscaledTime + 2f; // villagers can appear later (spawned by the game)
            if (newMap) { _skipLogged.Clear(); _heardSince = -1f; _pinned.Clear(); _noTemplateLogged.Clear(); _indexedScene = scene.handle; _following.Clear(); _hidden.Clear(); _copies.Clear(); _templates.Clear(); _holds.Clear(); _frozen.Clear(); _retryAfter.Clear(); }
            _local.Clear();
            foreach (var n in FindObjectsOfType<NPCCharacter>(true))
            {
                if (n == null || n.GetComponent<MonsterPuppet>() != null) continue;
                // A villager that walks from map to map may be kept outside the map's own objects.
                bool here = n.gameObject.scene == scene || (n.gameObject.scene.name == "DontDestroyOnLoad" && n.gameObject.activeInHierarchy);
                string why = here ? NotVillager(n) : "in " + n.gameObject.scene.name;
                if (why == null) { _local.Add(n); continue; }
                if (!string.IsNullOrEmpty(n.NPCKey) && !n.IsPlayer && why != "a monster" && _skipLogged.Add(n.NPCKey))
                    Plugin.Log.LogInfo($"Villager '{n.NPCKey}' ({n.name}) not shared here: {why}.");
            }
        }

        private bool IsFollowing(NPCCharacter n)
        {
            foreach (var f in _following.Values) if (f.Npc == n) return true;
            return false;
        }

        private void Update()
        {
            long t0 = Perf.T();
            try { UpdateTimed(); } finally { Perf.Add("VillagerSync", t0); }
        }

        private void UpdateTimed()
        {
            Watchdog.Step = "VillagerSync";
            bool control = MonsterSync.MapController != 0 && !MonsterSync.PuppetMode;
            bool follow = MonsterSync.PuppetMode;
            if (!control && !follow) { ReleaseAll(); ReleaseHolds(); return; }
            Reindex();
            TickMyHold(control);
            if (control) { ReleaseAll(); ApplyHolds(); Send(); }
            else { ReleaseHolds(); Drive(); LogSummary(); }
        }

        // ------------------------------------------------------------------ controller

        private void Send()
        {
            if (Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + SendInterval;
            var s = CoopSession.Instance;
            var list = new List<KeyValuePair<string, NPCCharacter>>();
            foreach (var n in _local) if (n != null && n.gameObject.activeInHierarchy) list.Add(new KeyValuePair<string, NPCCharacter>(IdOf(n), n));
            if (Time.unscaledTime >= _nextSendLog)
            {
                var keys = new List<string>(); foreach (var kv in list) keys.Add(kv.Value.NPCKey);
                string sig = $"Sending villagers in {HomeMaps.Current}: {MonsterSync.KindsOf(keys)}";
                if (sig != _lastSendSig) { _lastSendSig = sig; _nextSendLog = Time.unscaledTime + 5f; Plugin.Log.LogInfo(sig); }
            }
            if (list.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.VillagerState, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write((ushort)list.Count);
            foreach (var kv in list)
            {
                var n = kv.Value; var t = n.transform;
                w.Write(kv.Key);
                w.Write(t.position.x); w.Write(t.position.y); w.Write(t.position.z);
                NpcPose.Write(w, n);
                var anim = n.animator;
                if (anim != null && anim.isActiveAndEnabled && anim.layerCount > 0)
                {
                    var info = anim.GetCurrentAnimatorStateInfo(0);
                    w.Write(info.fullPathHash); w.Write(info.normalizedTime % 1f);
                }
                else { w.Write(0); w.Write(0f); }
            }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
        }

        // ------------------------------------------------------------------ followers

        internal void Receive(ulong owner, byte[] data)
        {
            if (!MonsterSync.PuppetMode || owner != MonsterSync.MapController) return;
            try
            {
                Reindex();
                using var r = Protocol.OpenPayload(data);
                if (r.ReadString() != HomeMaps.Current) return;
                if (_heardSince < 0f) _heardSince = Time.unscaledTime; // the controller told us its villagers here (maybe none)
                int n = r.ReadUInt16();
                for (int i = 0; i < n; i++)
                {
                    string id = r.ReadString();
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    NpcPose.Read(r, out int face, out float speed);
                    int hash = r.ReadInt32(); float time = r.ReadSingle();
                    // ours follows us / someone shows it live: that one is the real one (a copy here would be a second)
                    if (AnimalSync.FollowsUs(UidOfId(id)) || StaySync.ShownLive(UidOfId(id), OwnerOfId(id)))
                    {
                        if (_following.TryGetValue(id, out var was) && was.Npc != null && _copies.Contains(was.Npc))
                        {
                            _following.Remove(id);
                            _copies.Remove(was.Npc); _local.Remove(was.Npc);
                            Plugin.Log.LogInfo($"Copy of {was.Npc.NPCKey} ({UidOfId(id)}) goes: it follows {(AnimalSync.FollowsUs(UidOfId(id)) ? "us" : "its owner")} (the real one is shown).");
                            Destroy(was.Npc.gameObject);
                        }
                        continue;
                    }
                    if (!_following.TryGetValue(id, out var f) || f.Npc == null)
                    {
                        if (AnimalSync.RecentlyDead(UidOfId(id))) continue; // just killed: its last reports still come
                        if (StaySync.ShownLive(UidOfId(id), OwnerOfId(id))) continue; // following / ridden by someone: shown live
                        if (AnimalSync.SteeredHere(UidOfId(id))) continue; // we ride it / it plows for us: our machine drives it
                        // Don't fight the game: something we just paired/copied vanished again -> wait a while.
                        if (_retryAfter.TryGetValue(id, out float wait) && Time.unscaledTime < wait) continue;
                        _retryAfter[id] = Time.unscaledTime + 5f;
                        // Pair with the nearest of our villagers of the same kind that isn't taken yet.
                        string kind = KindOf(id);
                        ulong stayOwner = OwnerOfId(id);
                        if (SpouseShare.Hides(kind, stayOwner)) continue; // one Chef J / Chin in the world: only its holder's
                        NPCCharacter npc = null; float best = float.MaxValue;
                        foreach (var cand in _local)
                        {
                            if (cand == null || cand.NPCKey != kind || IsFollowing(cand)) continue;
                            // someone's stayer pairs only with that one; the map's own people only with the map's own
                            if (StaySync.StayOwner(cand) != stayOwner) continue;
                            if (!cand.gameObject.activeSelf && !_hidden.Contains(cand)) continue; // the game hides it (schedule, quest)
                            float d = Vector2.Distance(cand.transform.position, pos);
                            if (d < best) { best = d; npc = cand; }
                        }
                        if (npc == null) { npc = CreateCopy(kind, pos); if (npc != null) TagOthers(npc, id); } // a wanderer only the controller has
                        if (npc == null) continue;
                        if (!npc.gameObject.activeSelf) { npc.gameObject.SetActive(true); _hidden.Remove(npc); }
                        if (_following.Count == 0) _followSince = Time.unscaledTime;
                        f = new Follow { Npc = npc, Ai = npc.GetComponent<AIController>(), Body = npc.GetComponent<Rigidbody2D>(), Target = pos };
                        npc.transform.position = pos;
                        if (f.Ai != null) f.Ai.enabled = false;
                        if (f.Body != null) { f.BodyType = f.Body.bodyType; f.Body.bodyType = RigidbodyType2D.Kinematic; f.Body.velocity = Vector2.zero; }
                        _following[id] = f;
                        if (stayOwner != 0)
                        {
                            var ot = OwnerTag.Put(npc.gameObject, stayOwner); if (ot != null && string.IsNullOrEmpty(ot.Uid)) ot.Uid = UidOfId(id);
                            if (_copies.Contains(npc)) StaySync.MarkNotOurs(npc, stayOwner);
                            // a copy of a farm animal is that one animal (same id everywhere): not one with no id
                            if (_copies.Contains(npc) && AnimalSync.IsShared(npc) && string.IsNullOrEmpty(npc.UID)) npc.UID = UidOfId(id);
                        }
                    }
                    f.Target = pos; f.Face = face; f.Speed = speed; f.LastSeen = Time.unscaledTime;
                    var anim = f.Npc.animator;
                    if (anim != null && hash != 0 && hash != f.Hash && anim.isActiveAndEnabled && anim.HasState(0, hash))
                    {
                        if (hash != f.Pending) { f.Pending = hash; f.PendingSeen = 1; } else f.PendingSeen++;
                        if (f.PendingSeen >= 2)
                        {
                            f.Hash = hash;
                            if (anim.GetCurrentAnimatorStateInfo(0).fullPathHash != hash) anim.Play(hash, 0, time);
                        }
                    }
                    else f.Pending = 0;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Villager sync: {e.Message}"); }
        }

        /// <summary>Ours that may stand here (not taken, not someone's stayer whose owner's one went with them).</summary>
        private bool MayHide(NPCCharacter n) =>
            n != null && n.gameObject.activeSelf && !IsFollowing(n) && !_pinned.Contains(n) &&
            // the controller's one of this person went with them (their follower): ours still lives here
            !(StaySync.OtherHasKind(n.NPCKey) && StaySync.StayOwner(n) == 0);

        private void Drive()
        {
            // Just came into this map behind its controller: ours stay out of sight from the first frame and each one
            // appears once it is paired with the controller's (where it stands there) - not standing about first and
            // vanishing a moment later.
            int sc = SceneManager.GetActiveScene().handle;
            if (sc != _earlyScene)
            {
                _earlyScene = sc; _earlyAt = Time.unscaledTime; _early.Clear();
                foreach (var n in _local)
                    if (MayHide(n)) { n.gameObject.SetActive(false); _hidden.Add(n); _early.Add(n); }
                if (_early.Count > 0) Plugin.Log.LogInfo($"Villagers in {HomeMaps.Current}: ours ({_early.Count}) kept out of sight until paired with the map's controller's.");
            }
            // Nothing heard from the controller (it may have nobody here to tell us about): ours come back, as before.
            if (_early.Count > 0 && _heardSince < 0f && Time.unscaledTime - _earlyAt > 3f)
            {
                int back = 0;
                foreach (var n in _early) if (n != null && _hidden.Remove(n)) { n.gameObject.SetActive(true); back++; }
                _early.Clear();
                Plugin.Log.LogInfo($"Villagers in {HomeMaps.Current}: the map's controller told us of none: ours ({back}) shown again.");
            }
            else if (_early.Count > 0 && _heardSince >= 0f) _early.Clear();

            // Ours that the controller doesn't have (after a moment to pair up): hidden while we follow.
            // (Also when the controller has none here at all: ours that it doesn't have don't stand around.)
            if ((_following.Count > 0 && Time.unscaledTime - _followSince > 2f) || (_heardSince >= 0f && Time.unscaledTime - _heardSince > 2f))
                foreach (var n in _local)
                    if (MayHide(n)) { n.gameObject.SetActive(false); _hidden.Add(n); }

            // The controller stopped reporting one (it left / despawned there), or the game removed/hid ours: let go.
            List<string> stale = null;
            foreach (var kv in _following)
            {
                var fn = kv.Value.Npc;
                bool gone = fn == null || !fn.gameObject.activeInHierarchy;
                // ours became a follower of our player (we called them): ours to move now, let go at once
                if (!gone && !_copies.Contains(fn) && !IsVillager(fn)) { (stale ??= new List<string>()).Add(kv.Key); continue; }
                if (gone) _retryAfter[kv.Key] = Time.unscaledTime + 15f;
                if (gone || Time.unscaledTime - kv.Value.LastSeen > 3f) (stale ??= new List<string>()).Add(kv.Key);
            }
            if (stale != null)
                foreach (var id in stale)
                {
                    var f0 = _following[id];
                    if (f0.Npc != null && _copies.Remove(f0.Npc)) { _local.Remove(f0.Npc); Destroy(f0.Npc.gameObject); }
                    else if (f0.Npc != null) { if (f0.Ai != null) f0.Ai.enabled = true; if (f0.Body != null) f0.Body.bodyType = f0.BodyType; NpcPose.Release(f0.Npc); }
                    _following.Remove(id);
                }

            SwapCopiesForReal();

            float k = 1f - Mathf.Exp(-12f * Time.deltaTime);
            foreach (var f in _following.Values)
            {
                if (f.Npc == null) continue;
                var t = f.Npc.transform;
                t.position = Vector3.Distance(t.position, f.Target) > 6f ? f.Target : Vector3.Lerp(t.position, f.Target, k);
                if (f.Body != null) { f.Body.position = t.position; f.Body.velocity = Vector2.zero; }
                NpcPose.Apply(f.Npc, f.Face, f.Speed);
            }
        }

        private float _nextSwapCheck;

        /// <summary>
        /// We showed a copy of a villager our map didn't have (yet); now the game brings in its own one (a visitor
        /// arriving, a schedule): that one follows the controller instead, and the copy goes - never two of them.
        /// </summary>
        private void SwapCopiesForReal()
        {
            if (_copies.Count == 0 || Time.unscaledTime < _nextSwapCheck) return;
            _nextSwapCheck = Time.unscaledTime + 1f;
            var all = FindObjectsOfType<NPCCharacter>();
            foreach (var id in new List<string>(_following.Keys))
            {
                var f = _following[id];
                if (f.Npc == null || !_copies.Contains(f.Npc)) continue;
                string kind = KindOf(id);
                NPCCharacter real = null;
                foreach (var n in all)
                    if (n != null && n.NPCKey == kind && !_copies.Contains(n) && n.gameObject.activeInHierarchy && !IsFollowing(n) &&
                        n.gameObject.scene == SceneManager.GetActiveScene() && StaySync.StayOwner(n) == OwnerOfId(id) &&
                        n.GetComponent<LiveTarget>() == null && !n.transform.root.name.StartsWith("SanthaiCoop")) { real = n; break; }
                if (real == null) continue;
                var copy = f.Npc;
                _copies.Remove(copy); _local.Remove(copy);
                Destroy(copy.gameObject);
                if (!_local.Contains(real)) _local.Add(real);
                _hidden.Remove(real);
                f.Npc = real;
                f.Ai = real.GetComponent<AIController>();
                f.Body = real.GetComponent<Rigidbody2D>();
                if (f.Ai != null) f.Ai.enabled = false;
                if (f.Body != null) { f.BodyType = f.Body.bodyType; f.Body.bodyType = RigidbodyType2D.Kinematic; f.Body.velocity = Vector2.zero; }
                real.transform.position = f.Target;
                f.Hash = 0;
                Plugin.Log.LogInfo($"Villager '{kind}': our own one appeared; it follows the map's controller now (copy removed).");
            }
        }

        /// <summary>
        /// Killed on someone's screen: the one here that follows the controller goes now (a copy is removed, ours is
        /// hidden until its owner's game takes it off the list), and isn't paired again meanwhile.
        /// </summary>
        internal bool DropDead(NPCCharacter npc)
        {
            if (npc == null) return false;
            string key = null;
            foreach (var kv in _following) if (kv.Value.Npc == npc) { key = kv.Key; break; }
            if (key == null) return false;
            _following.Remove(key);
            _retryAfter[key] = Time.unscaledTime + 30f;
            if (_copies.Remove(npc)) { _local.Remove(npc); Destroy(npc.gameObject); }
            else { npc.gameObject.SetActive(false); _hidden.Add(npc); }
            return true;
        }

        /// <summary>Someone's pet / person that stayed here follows them now (shown live): our copy of it goes at once.</summary>
        internal void DropStayer(ulong owner, string uid, bool shared)
        {
            foreach (var id in new List<string>(_following.Keys))
            {
                if (UidOfId(id) != uid || (!shared && OwnerOfId(id) != owner)) continue;
                var f = _following[id];
                if (f.Npc == null || !_copies.Contains(f.Npc)) continue;
                _following.Remove(id);
                _retryAfter[id] = Time.unscaledTime + 8f;
                _copies.Remove(f.Npc); _local.Remove(f.Npc);
                Plugin.Log.LogInfo($"Copy of {f.Npc.NPCKey} ({uid}) goes: it follows its owner now (shown live).");
                Destroy(f.Npc.gameObject);
            }
        }

        /// <summary>Show this one (any of the controller's with this id) again as soon as it is reported.</summary>
        internal void AllowAgain(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return;
            foreach (var id in new List<string>(_retryAfter.Keys)) if (UidOfId(id) == uid) _retryAfter.Remove(id);
        }

        /// <summary>This one follows the map's controller here (its game code is off meanwhile).</summary>
        internal bool IsPuppet(NPCCharacter npc)
        {
            if (npc == null) return false;
            foreach (var f in _following.Values) if (f.Npc == npc) return true;
            return false;
        }

        /// <summary>One of ours here is ours to run now (we called it / ride it, or it was handed to us): let it go at once.</summary>
        internal void Forget(NPCCharacter npc)
        {
            if (npc == null) return;
            foreach (var id in new List<string>(_following.Keys))
            {
                var f = _following[id];
                if (f.Npc != npc) continue;
                if (f.Ai != null) f.Ai.enabled = true;
                if (f.Body != null) f.Body.bodyType = f.BodyType;
                NpcPose.Release(npc);
                _following.Remove(id);
                _retryAfter[id] = Time.unscaledTime + 30f;
            }
            _copies.Remove(npc); _local.Remove(npc); _hidden.Remove(npc); _pinned.Remove(npc);
        }

        /// <summary>We control the map again (or are alone): villagers think for themselves.</summary>
        private void ReleaseAll()
        {
            // (runs every frame while we control the map: only the switch from following to controlling does anything -
            // asking StaySync for a fresh look every frame cost ~13 ms a frame)
            bool was = _heardSince >= 0f || _hidden.Count > 0 || _following.Count > 0;
            _heardSince = -1f;
            _earlyScene = -1; _early.Clear();
            if (!was) return;
            StaySync.KeepSoon(); // (left standing for someone, hidden meanwhile: kept or gone now, not shown twice)
            foreach (var n in _hidden) if (n != null) n.gameObject.SetActive(true);
            _hidden.Clear();
            if (_following.Count == 0) return;
            foreach (var kv in _following)
            {
                var f = kv.Value;
                if (f.Npc == null) continue;
                // a copy of someone's animal / follower left here: we keep that one for them ourselves now (no second one)
                if (_copies.Contains(f.Npc) && OwnerOfId(kv.Key) != 0)
                {
                    _copies.Remove(f.Npc); _local.Remove(f.Npc);
                    Destroy(f.Npc.gameObject);
                    StaySync.KeepSoon();
                    continue;
                }
                if (f.Ai != null) f.Ai.enabled = true;
                if (f.Body != null) f.Body.bodyType = f.BodyType;
                NpcPose.Release(f.Npc);
            }
            _following.Clear();
        }
    
        // ------------------------------------------------------------------ copies of wanderers

        private readonly Dictionary<string, GameObject> _templates = new Dictionary<string, GameObject>();
        private readonly Dictionary<string, float> _retryAfter = new Dictionary<string, float>();
        private readonly HashSet<string> _noTemplateLogged = new HashSet<string>();
        private string _lastSendSig = "";
        private float _nextSendLog, _nextSummary;

        /// <summary>Once per map, a few seconds into following: what we follow, copied and hid (for bug reports).</summary>
        private void LogSummary()
        {
            if (_following.Count == 0 || Time.unscaledTime - _followSince < 6f || Time.unscaledTime < _nextSummary) return;
            _nextSummary = Time.unscaledTime + 10f;
            var sb = new StringBuilder($"Villagers in {HomeMaps.Current} (following the map's controller): ");
            var kinds = new SortedDictionary<string, int>();
            foreach (var f in _following.Values) if (f.Npc != null) { kinds.TryGetValue(f.Npc.NPCKey, out int c); kinds[f.Npc.NPCKey] = c + 1; }
            foreach (var kv in kinds) sb.Append(kv.Key).Append(kv.Value > 1 ? "x" + kv.Value : "").Append(' ');
            sb.Append($"| copies {_copies.Count}");
            if (_hidden.Count > 0)
            {
                sb.Append(" | hidden (controller doesn't have them): ");
                foreach (var n in _hidden) if (n != null) sb.Append(n.NPCKey).Append(' ');
            }
            string line = sb.ToString();
            if (line == _lastSummary) return;
            _lastSummary = line;
            Plugin.Log.LogInfo(line);
        }
        private string _lastSummary = "";

        private GameObject TemplateFor(string kind)
        {
            if (_templates.TryGetValue(kind, out var t) && t != null) return t;
            t = null;
            // A wanderer of this kind already living in this map is the best template (fully set up, shows).
            bool spawnerKind = false;
            foreach (var sp in Resources.FindObjectsOfTypeAll<Spawner>())
                if (sp != null && sp.Spawn != null && sp.gameObject.scene.IsValid())
                    foreach (var prefab in sp.Spawn)
                    {
                        var pn = prefab != null ? prefab.GetComponent<NPCCharacter>() : null;
                        if (pn != null && pn.NPCKey == kind) spawnerKind = true;
                    }
            if (spawnerKind)
                foreach (var n in FindObjectsOfType<NPCCharacter>())
                    if (n != null && n.NPCKey == kind && n.gameObject.scene == SceneManager.GetActiveScene()) { _templates[kind] = n.gameObject; return n.gameObject; }
            foreach (var sp in Resources.FindObjectsOfTypeAll<Spawner>())
            {
                if (sp == null || sp.Spawn == null) continue;
                foreach (var prefab in sp.Spawn)
                {
                    var n = prefab != null ? prefab.GetComponent<NPCCharacter>() : null;
                    if (n != null && n.NPCKey == kind) { t = prefab; break; }
                }
                if (t != null) break;
            }
            // Not from a spawner here (a random visitor, an animal...): the game's own prefab - but never a second copy
            // of someone this map already has (grandma, shopkeepers... their scripts start quests / remove duplicates).
            if (t == null)
            {
                bool hereAlready = false;
                foreach (var n in FindObjectsOfType<NPCCharacter>(true))
                    if (n != null && n.NPCKey == kind && n.gameObject.scene == SceneManager.GetActiveScene() && !_copies.Contains(n)) { hereAlready = true; break; }
                if (!hereAlready) t = GameTemplates.Find(kind);
            }
            // a pet / follower kind (only in the game's resources)
            if (t == null && Santhai.npcManger != null) { var r = Santhai.npcManger.FindNPCObjectResourceByKey(kind); if (r != null) t = r.gameObject; }
            _templates[kind] = t;
            return t;
        }

        /// <summary>Our copy of one only the map's controller has.</summary>
        internal static bool IsCopy(NPCCharacter n) => n != null && Instance != null && Instance._copies.Contains(n);

        /// <summary>
        /// A copy made for another player's pet / person left here: theirs - their name over it, and an id apart from
        /// ours (quest people have one fixed id for every player: talking to it, the game took it for our own and put it
        /// in our follower list - a second Chef J that then went everywhere with us).
        /// </summary>
        private static void TagOthers(NPCCharacter npc, string id)
        {
            ulong o = OwnerOfId(id);
            var s = CoopSession.Instance;
            if (o == 0 || s == null || o == s.Me.m_SteamID || npc.GetComponent<OwnerTag>() != null) return;
            var ot = OwnerTag.Put(npc.gameObject, o);
            if (ot != null) ot.Uid = UidOfId(id);
            npc.CanSaveData = false;
            StaySync.MarkNotOurs(npc, o);
        }

        private NPCCharacter CreateCopy(string kind, Vector3 pos)
        {
            var template = TemplateFor(kind);
            if (template == null)
            {
                if (_noTemplateLogged.Add(kind)) Plugin.Log.LogInfo($"Villager '{kind}' is only on the controller's screen; this map has its own (hidden by the game) or no prefab exists: not copied.");
                return null;
            }
            try
            {
                if (_holder == null) { _holder = new GameObject("SanthaiCoop.VillagerHolder"); _holder.SetActive(false); DontDestroyOnLoad(_holder); }
                var go = Instantiate(template, pos, template.transform.rotation, _holder.transform);
                go.name = kind + " (co-op)";
                var npc = go.GetComponent<NPCCharacter>();
                if (npc == null) { Destroy(go); return null; }
                var ai = go.GetComponent<AIController>();
                if (ai != null) ai.enabled = false;
                go.SetActive(true);
                go.transform.SetParent(null, true);
                SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
                go.transform.position = pos;
                npc.IsAlive = true;
                if (!template.scene.IsValid()) GameTemplates.ReplaySpawnStart(go, kind);
                GameTemplates.FixSize(go, kind);
                _copies.Add(npc);
                _local.Add(npc);
                Plugin.Log.LogInfo($"Copied wandering villager '{kind}' (the map's controller has it, we didn't).");
                return npc;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Villager copy '{kind}': {e.Message}"); return null; }
        }

        // ------------------------------------------------------------------ hold while someone talks to it

        private static NPCCharacter _usedNpc;   // the villager we last talked to / used
        private static float _usedAt;
        private NPCCharacter _myHold;
        private string _myHoldId;
        private float _nextHoldSend;

        /// <summary>id (controller's) -> who holds it -> until when.</summary>
        private readonly Dictionary<string, Dictionary<ulong, float>> _holds = new Dictionary<string, Dictionary<ulong, float>>();
        private class Frozen { public NPCCharacter Npc; public AIController Ai; public Rigidbody2D Body; public RigidbodyType2D BodyType; public bool AiWas; public Vector3 Pos; public int Face; }
        private readonly Dictionary<string, Frozen> _frozen = new Dictionary<string, Frozen>();

        /// <summary>NPCs the player talked to / a dialog points at: never hidden again in this map (dialog buttons talk to them).</summary>
        private static readonly HashSet<NPCCharacter> _pinned = new HashSet<NPCCharacter>();

        internal static void Pin(GameObject go)
        {
            if (go == null) return;
            var npc = go.GetComponentInParent<NPCCharacter>();
            if (npc == null) return;
            _pinned.Add(npc);
            if (!npc.gameObject.activeSelf && Instance != null && Instance._hidden.Remove(npc))
            {
                npc.gameObject.SetActive(true);
                Plugin.Log.LogInfo($"Showing {npc.NPCKey} again (a dialog uses it).");
            }
        }

        internal static void OnUsed(Component c)
        {
            if (c == null) return;
            var npc = c.GetComponentInParent<NPCCharacter>();
            if (npc == null) return;
            Pin(npc.gameObject);
            if (!IsVillager(npc)) return;
            _usedNpc = npc; _usedAt = Time.unscaledTime;
        }

        /// <summary>The villager we're using: from talking to it (or opening its shop...) until its window closes.</summary>
        private static NPCCharacter TalkingTo()
        {
            if (_usedNpc == null) return null;
            var hud = Santhai.HUD;
            bool busy = false;
            try { busy = hud != null && (hud.IsTalking() || hud.IsSelling() || PlayerSync.GameUiCovering); } catch { }
            if (busy) _usedAt = Time.unscaledTime;
            else if (Time.unscaledTime - _usedAt > 1.5f) { _usedNpc = null; return null; } // window closed (1.5 s to open)
            return _usedNpc.gameObject.activeInHierarchy ? _usedNpc : null;
        }

        /// <summary>The controller's id for one of our villagers; for one we don't follow (yet): its kind, found there by place.</summary>
        private string ControllerIdOf(NPCCharacter npc, bool control)
        {
            if (control) return IdOf(npc);
            foreach (var kv in _following) if (kv.Value.Npc == npc) return kv.Key;
            return npc.NPCKey + "#?";
        }

        private void TickMyHold(bool control)
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            var npc = TalkingTo();
            string id = npc != null && npc.gameObject.scene == SceneManager.GetActiveScene() ? ControllerIdOf(npc, control) : null;
            if (id != _myHoldId)
            {
                if (_myHoldId != null) SetHold(_myHoldId, false, control);
                _myHoldId = id; _myHold = npc; _nextHoldSend = 0f;
            }
            if (_myHoldId != null && Time.unscaledTime >= _nextHoldSend)
            {
                if (_nextHoldSend == 0f) Plugin.Log.LogInfo($"Talking to {_myHold?.NPCKey} -> it holds still for everyone ({(control ? "we control this map" : "asking the map's controller")}).");
                _nextHoldSend = Time.unscaledTime + 0.5f;
                SetHold(_myHoldId, true, control);
            }
        }

        /// <summary>It is ridden / plows / follows someone now: whoever talked to it, it isn't held still any more.</summary>
        internal void EndHold(NPCCharacter npc)
        {
            if (npc == null) return;
            if (_usedNpc == npc) _usedNpc = null;
            foreach (var kv in new List<KeyValuePair<string, Frozen>>(_frozen))
                if (kv.Value.Npc == npc) { _holds.Remove(kv.Key); Unfreeze(kv.Key); }
        }

        private static bool Busy(NPCCharacter n) => n != null && (n.SceneStay == "Following" || AnimalSync.SteeredHere(AnimalSync.UidOf(n)));

        private void SetHold(string id, bool on, bool control)
        {
            var s = CoopSession.Instance;
            if (control) { Hold(s.Me.m_SteamID, id, on); return; }
            using var w = Protocol.BeginOwned(MsgType.VillagerHold, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(id);
            w.Write(on);
            var at = _myHold != null ? _myHold.transform.position : Vector3.zero;
            w.Write(at.x); w.Write(at.y);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal void ReceiveHold(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString(), id = r.ReadString();
                bool on = r.ReadBoolean();
                var at = new Vector2(r.ReadSingle(), r.ReadSingle());
                if (scene != HomeMaps.Current) return;
                if (MonsterSync.PuppetMode) return; // only the map's controller holds villagers
                if (id.EndsWith("#?"))
                {
                    // They talk to one they haven't paired yet: the nearest of that kind here.
                    string kind = KindOf(id); NPCCharacter best = null; float bd = 4f;
                    foreach (var n in _local)
                    {
                        if (n == null || n.NPCKey != kind) continue;
                        float d = Vector2.Distance(n.transform.position, at);
                        if (d < bd) { bd = d; best = n; }
                    }
                    if (best == null) return;
                    id = IdOf(best);
                }
                if (on && !_holds.ContainsKey(id)) Plugin.Log.LogInfo($"{CoopSession.Instance?.NameOf(new Steamworks.CSteamID(owner))} talks to {KindOf(id)}: holding it still.");
                Hold(owner, id, on);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Villager hold: {e.Message}"); }
        }

        private void Hold(ulong who, string id, bool on)
        {
            if (!_holds.TryGetValue(id, out var by)) _holds[id] = by = new Dictionary<ulong, float>();
            if (on) by[who] = Time.unscaledTime + 2f; // refreshed every 0.5 s while talking
            else by.Remove(who);
        }

        /// <summary>Controller: villagers someone is talking to stand still (and so they do on every screen).</summary>
        private void ApplyHolds()
        {
            float now = Time.unscaledTime;
            var held = new HashSet<string>();
            foreach (var kv in _holds)
            {
                foreach (var who in new List<ulong>(kv.Value.Keys)) if (kv.Value[who] < now) kv.Value.Remove(who);
                if (kv.Value.Count > 0) held.Add(kv.Key);
            }
            foreach (var id in held)
            {
                if (_frozen.ContainsKey(id)) continue;
                NPCCharacter npc = null;
                foreach (var n in _local) if (n != null && IdOf(n) == id) { npc = n; break; }
                if (npc == null || Busy(npc)) continue;
                var f = new Frozen { Npc = npc, Ai = npc.GetComponent<AIController>(), Body = npc.GetComponent<Rigidbody2D>(), Pos = npc.transform.position, Face = npc.FaceDir };
                if (f.Ai != null) { f.AiWas = f.Ai.enabled; f.Ai.enabled = false; }
                if (f.Body != null) { f.BodyType = f.Body.bodyType; f.Body.velocity = Vector2.zero; f.Body.bodyType = RigidbodyType2D.Kinematic; }
                NpcPose.Apply(npc, f.Face, 0f);
                _frozen[id] = f;
                Plugin.Log.LogInfo($"Villager {npc.NPCKey} holds still (someone is talking to it).");
            }
            List<string> free = null;
            foreach (var kv in _frozen)
            {
                if (held.Contains(kv.Key) && kv.Value.Npc != null && !Busy(kv.Value.Npc))
                {
                    // Whatever the game's scripts try, it stays where it was talked to.
                    var fr = kv.Value;
                    if (fr.Ai != null && fr.Ai.enabled) fr.Ai.enabled = false;
                    fr.Npc.transform.position = fr.Pos;
                    if (fr.Body != null) { fr.Body.position = fr.Pos; fr.Body.velocity = Vector2.zero; }
                    continue;
                }
                (free ??= new List<string>()).Add(kv.Key);
            }
            if (free != null) foreach (var id in free) Unfreeze(id);
        }

        private void Unfreeze(string id)
        {
            if (!_frozen.TryGetValue(id, out var f)) return;
            _frozen.Remove(id);
            if (f.Npc == null) return;
            if (f.Ai != null) f.Ai.enabled = f.AiWas || f.Ai.enabled;
            if (f.Body != null) f.Body.bodyType = f.BodyType;
            NpcPose.Release(f.Npc);
        }

        private void ReleaseHolds()
        {
            if (_frozen.Count == 0) return;
            foreach (var id in new List<string>(_frozen.Keys)) Unfreeze(id);
        }

        [HarmonyPatch]
        private static class HoldPatches
        {
            [HarmonyPostfix, HarmonyPatch(typeof(InteractiveTrigger), nameof(InteractiveTrigger.DoActive))]
            private static void AfterDoActive(InteractiveTrigger __instance)
            {
                try
                {
                    OnUsed(__instance.transform);
                    if (__instance.Self != null) OnUsed(__instance.Self.transform);
                    if (__instance.Target != null) OnUsed(__instance.Target.transform);
                }
                catch { }
            }

            /// <summary>A dialog button sends its message to the NPC: make sure that NPC is there to get it.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(GUIDialog), nameof(GUIDialog.CallAction))]
            private static void BeforeCallAction(GUIDialog __instance) { try { Pin(__instance.NPCObject); } catch { } }

            [HarmonyPrefix, HarmonyPatch(typeof(GUIDialog), nameof(GUIDialog.ReadDialog))]
            private static void BeforeReadDialog(GUIDialog __instance)
            {
                try { Pin(__instance.NPCObject); Pin(Santhai.CurrentTalkingTo); } catch { }
            }

            /// <summary>An NPC's speech bubble is its own object: hide it while its owner can't be seen.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ChatBox), "Update")]
            private static void AfterChatBox(ChatBox __instance)
            {
                try
                {
                    var owner = __instance.Owner;
                    if (owner == null || !__instance.gameObject.activeSelf) return;
                    var npc = owner.GetComponent<NPCCharacter>();
                    bool hidden = !owner.activeInHierarchy || (npc != null && Instance != null && Instance._hidden.Contains(npc)) || !Visible(owner);
                    if (hidden) __instance.SetVisible(false);
                }
                catch { }
            }

            private static readonly Dictionary<int, (float at, bool visible)> _visibleCache = new Dictionary<int, (float, bool)>();

            private static bool Visible(GameObject go)
            {
                int id = go.GetInstanceID();
                if (_visibleCache.TryGetValue(id, out var c) && Time.unscaledTime - c.at < 0.5f) return c.visible;
                bool v = false;
                foreach (var r in go.GetComponentsInChildren<SpriteRenderer>())
                    if (r.enabled && r.color.a > 0.05f && r.sprite != null) { v = true; break; }
                if (_visibleCache.Count > 300) _visibleCache.Clear();
                _visibleCache[id] = (Time.unscaledTime, v);
                return v;
            }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.OpenNPCDialogByNPC))]
            private static void AfterDialog(GameObject npc) { try { if (npc != null) OnUsed(npc.transform); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.OpenNPCInventory))]
            private static void AfterShop(GameObject npc) { try { if (npc != null) OnUsed(npc.transform); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.OpenGive))]
            private static void AfterGive(GameObject npc) { try { if (npc != null) OnUsed(npc.transform); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.OpenGiveNPC))]
            private static void AfterGiveNpc(GameObject npc) { try { if (npc != null) OnUsed(npc.transform); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.OnFocusObject), typeof(GameObject))]
            private static void AfterFocus(GameObject obj) { try { if (obj != null) OnUsed(obj.transform); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(InteractiveTriggerClick), nameof(InteractiveTriggerClick.DoActive))]
            private static void AfterClickActive(InteractiveTriggerClick __instance)
            {
                try { OnUsed(__instance.transform); } catch { }
            }
        }
    }
}
