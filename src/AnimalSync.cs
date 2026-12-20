using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Farm animals (cows, buffaloes, pigs, chickens...) in the host's world. Each animal is its raiser's: its hunger,
    /// sickness, growth and milk / eggs live in the owner's follower list and save, and the owner's game runs them.
    ///   - Everyone sees the same state on the animal: hungry / sick bubbles, and "collect" when it has something.
    ///   - Anyone can collect (the items go to whoever collects) or heal it: the owner's animal is told.
    ///   - Killing someone else's animal for meat: only its owner.
    ///   - Feeding troughs are one per map for everyone (the game keeps one per player): the host keeps the level,
    ///     whoever fills it or whose animals eat from it changes that one level. Kept with the world.
    /// </summary>
    internal static class AnimalSync
    {
        internal const byte Hungry = 1, Sick = 2, Ready = 4;
        private const byte ActCollect = 1, ActHeal = 2, ActKill = 3, ActDied = 4;

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        private static readonly Dictionary<string, byte> _flags = new Dictionary<string, byte>();
        private static readonly Dictionary<string, float> _collectedAt = new Dictionary<string, float>();
        private static float _nextLook;

        private static string K(ulong owner, string uid) => owner + "/" + uid;

        internal static byte FlagsOf(NPCFollower f)
        {
            if (f == null || !f.CanFarm) return 0;
            return (byte)((f.IsHungry ? Hungry : 0) | (f.IsSicked > 0f ? Sick : 0) | (f.IsSpawned ? Ready : 0));
        }

        internal static void SetFlags(ulong owner, string uid, byte flags)
        {
            if (string.IsNullOrEmpty(uid)) return;
            string k = K(owner, uid);
            // collected here: "ready" again only once the owner said it had nothing (no second collect meanwhile)
            if ((flags & Ready) == 0) _collectedAt.Remove(k);
            _flags[k] = flags;
        }

        /// <summary>Someone else's animal (copy here): whose and which.</summary>
        private static bool OthersAnimal(NPCCharacter n, out ulong owner, out string uid)
        {
            owner = 0; uid = null;
            if (n == null || !CoopFlow.InSharedWorld) return false;
            var c = n.GetComponent<StayCopy>();
            if (c != null) { owner = c.Owner; uid = c.Uid; }
            else
            {
                var t = n.GetComponent<OwnerTag>();
                if (t != null) { owner = t.Owner; uid = t.Uid; }
            }
            return owner != 0 && owner != Me && !string.IsNullOrEmpty(uid);
        }

        // ------------------------------------------------------------------ tick

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { TrackWorld(); _flags.Clear(); _collectedAt.Clear(); _levels.Clear(); _seeded.Clear(); _dead.Clear(); return; }
            TrackWorld();
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || Time.unscaledTime < _nextLook) return;
            _nextLook = Time.unscaledTime + 0.25f;
            ShowStates();
            Troughs();
            if (_plowed != null || _plowCopy != null)
            {
                if (PlowingNow(_plowed)) _plowStoppedAt = -1f;
                else if (_plowStoppedAt < 0f) _plowStoppedAt = Time.unscaledTime;
                else if (Time.unscaledTime - _plowStoppedAt > 5f) PlowEnded(); // (normally ended when it stops being shown live)
            }
            GiveToHost();
            TakeTimeouts();
        }

        /// <summary>The owner's state on the copies of their animals here.</summary>
        private static void ShowStates()
        {
            var emo = Santhai.emotion;
            for (int i = OwnerTag.All.Count - 1; i >= 0; i--)
            {
                var t = OwnerTag.All[i];
                if (t == null || t.GetComponent<LiveTarget>() != null) continue; // following someone: their game shows it
                var n = t.GetComponent<NPCCharacter>();
                if (!OthersAnimal(n, out ulong owner, out string uid)) continue;
                string k = K(owner, uid);
                if (!_flags.TryGetValue(k, out byte f)) continue;
                bool ready = (f & Ready) != 0 && !_collectedAt.ContainsKey(k);
                n.Spawned = ready;
                n.IsSicked = (f & Sick) != 0 ? 1f : 0f;
                if (emo == null) continue;
                if (n.IsCanHungry) emo.Emotioning("Hungry", ref n.emotionHungry, (f & Hungry) != 0, n.transform, n.EmotionOffset, isstatic: true);
                emo.Emotioning("Sick", ref n.emotionSicked, (f & Sick) != 0, n.transform, n.EmotionOffset, isstatic: true);
            }
            // a collect the owner never answered (left meanwhile): offer it again after a while
            if (_collectedAt.Count > 0)
            {
                List<string> old = null;
                foreach (var kv in _collectedAt) if (Time.unscaledTime - kv.Value > 30f) (old ??= new List<string>()).Add(kv.Key);
                if (old != null) foreach (var k in old) _collectedAt.Remove(k);
            }
        }

        // ------------------------------------------------------------------ killed: corpse on every screen

        private static readonly Dictionary<string, float> _dead = new Dictionary<string, float>();
        private static GameObject _corpseHolder;
        private static int _deathCounter;

        /// <summary>Killed a moment ago (on any screen): its stand-ins aren't made again while the last reports come.</summary>
        internal static bool RecentlyDead(string uid)
        {
            if (string.IsNullOrEmpty(uid) || _dead.Count == 0) return false;
            if (!_dead.TryGetValue(uid, out float until)) return false;
            if (Time.unscaledTime < until) return true;
            _dead.Remove(uid);
            return false;
        }

        private static void MarkDead(string uid) { if (!string.IsNullOrEmpty(uid)) _dead[uid] = Time.unscaledTime + 20f; }

        private class KillInfo
        {
            public ulong Owner; public string Uid; public bool Tell;
            public HashSet<int> Before; public Vector3 At; public string Key;
        }

        /// <summary>We killed an animal here: everyone in this map sees it die where it stood, its corpse falling like ours.</summary>
        private static void TellDied(NPCCharacter npc, KillInfo k)
        {
            var s = S;
            MarkDead(k.Uid);
            if (s == null || !s.InLobby) return;
            string id = "pet|" + HomeMaps.Current + "|" + (k.Uid ?? k.Key) + "|" + Me + "|" + (++_deathCounter);
            var t = WorldObjectSync.LeadRemains(npc, k.Before, k.At, id);
            var pos = t != null ? t.position : k.At;
            var rotZ = t != null ? t.eulerAngles.z : 0f;
            var sc = t != null ? t.localScale : npc.transform.localScale;
            var pl = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            float face = pl != null ? pl.transform.localScale.x : 1f;
            using var w = Protocol.BeginOwned(MsgType.AnimalAct, s.Me.m_SteamID, out var ms);
            w.Write(0UL); w.Write(k.Uid ?? ""); w.Write(ActDied);
            w.Write(HomeMaps.Current); w.Write(k.Key ?? "");
            w.Write(pos.x); w.Write(pos.y); w.Write(rotZ); w.Write(sc.x); w.Write(sc.y); w.Write(face);
            w.Write(t != null ? id : "");
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"Killed {k.Key} ({k.Uid}): its death shown on the others' screens{(t != null ? ", corpse streamed as it falls" : " (no corpse found here)")}.");
        }

        private static void ReceiveDied(ulong from, string uid, BinaryReader r)
        {
            string scene = r.ReadString(), key = r.ReadString();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            float rotZ = r.ReadSingle(); var sc = new Vector3(r.ReadSingle(), r.ReadSingle(), 1f);
            float face = r.ReadSingle();
            string remainsId = r.ReadString();
            MarkDead(uid);
            if (scene != HomeMaps.Current || Santhai.IsLoadingScene) return;
            string who = S?.InGameName(from) ?? "?";
            NPCCharacter here = null;
            var t = FindByUid(uid);
            if (t != null) here = t.GetComponent<NPCCharacter>();
            if (here == null && string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(key))
            {
                // the nearest one of that kind (one with no id of its own in a list)
                float best = 3f;
                foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                    if (n != null && n.NPCKey == key && n.IsAlive && n.gameObject.scene == SceneManager.GetActiveScene())
                    { float d = Vector2.Distance(n.transform.position, pos); if (d < best) { best = d; here = n; } }
            }
            var kind = here != null ? here : (Santhai.npcManger != null && key != "" ? Santhai.npcManger.FindNPCObjectResourceByKey(key) : null);
            var corpse = SpawnCorpse(kind, here != null ? here.transform.position : pos, pos, rotZ, sc, face);
            if (corpse != null && remainsId != "") WorldObjectSync.FollowRemains(remainsId, corpse.transform);
            if (here != null) RemoveStandIn(here, uid);
            Plugin.Log.LogInfo($"{who} killed {key} ({uid}) here: {(here != null ? "it died where it stood" : "not shown here")}, " +
                               $"{(corpse != null ? "corpse shown" : "no corpse")}.");
        }

        /// <summary>The game's corpse for this kind (what its death leaves), only to look at: no drops, nothing to carve.</summary>
        private static GameObject SpawnCorpse(NPCCharacter kind, Vector3 from, Vector3 pos, float rotZ, Vector3 scale, float face)
        {
            var dr = kind != null ? kind.DeadReplace : null;
            if (dr == null) return null;
            try
            {
                if (_corpseHolder == null) { _corpseHolder = new GameObject("SanthaiCoop.CorpseHolder"); _corpseHolder.SetActive(false); Object.DontDestroyOnLoad(_corpseHolder); }
                var go = Object.Instantiate(dr, pos, Quaternion.Euler(0f, 0f, rotZ), _corpseHolder.transform);
                go.name = "Coop_" + dr.name;
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    string tn = mb.GetType().Name;
                    if (tn.StartsWith("Drop") || mb is ConsumeObject || mb is ResourceHavest || mb is InteractiveTrigger || mb is ItemDrop)
                        try { Object.DestroyImmediate(mb); } catch { }
                }
                go.transform.SetParent(null, true);
                SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
                go.transform.position = pos;
                go.transform.rotation = Quaternion.Euler(0f, 0f, rotZ);
                if (kind.KeepScale && Mathf.Abs(scale.x) > 1e-4f && Mathf.Abs(scale.y) > 1e-4f) go.transform.localScale = new Vector3(scale.x, scale.y, go.transform.localScale.z);
                go.SendMessageUpwards("ApplyBloodColor", kind.BloodColorSet, SendMessageOptions.DontRequireReceiver);
                var rb = go.GetComponentInChildren<Rigidbody2D>();
                if (rb != null) rb.AddForce(new Vector2(-face * kind.ForceDead.x, kind.ForceDead.y), ForceMode2D.Impulse);
                Object.Destroy(go, Santhai.AdvancedShader ? kind.DeadLifeTime : kind.DeadLifeTime * 0.3f);
                if (kind.DeadSound != null && kind.DeadSound.Length > 0)
                {
                    var clip = kind.DeadSound[Random.Range(0, kind.DeadSound.Length)];
                    if (clip != null) Santhai.Play3DSound(clip, from, Santhai.SFXVolume);
                }
                return go;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Animal corpse: {e.Message}"); return null; }
        }

        /// <summary>What stood for the killed one here goes (ours too: its owner's game takes it off the list).</summary>
        private static void RemoveStandIn(NPCCharacter n, string uid)
        {
            if (n == null) return;
            if (n.emotionHungry != null) Object.Destroy(n.emotionHungry);
            if (n.emotionSicked != null) Object.Destroy(n.emotionSicked);
            var vs = VillagerSync.Instance;
            if (vs != null && vs.DropDead(n)) return;
            if (n.GetComponent<StayCopy>() != null) { StaySync.Forget(uid); Object.Destroy(n.gameObject); return; }
            n.gameObject.SetActive(false); // someone's live one (they remove it), or ours (taken off our list when told)
        }

        // ------------------------------------------------------------------ acts on someone's animal

        private static void SendAct(ulong owner, string uid, byte act)
        {
            var s = S;
            if (s == null || !s.InLobby) return;
            using var w = Protocol.BeginOwned(MsgType.AnimalAct, s.Me.m_SteamID, out var ms);
            w.Write(owner); w.Write(uid); w.Write(act);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveAct(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                ulong target = r.ReadUInt64(); string uid = r.ReadString(); byte act = r.ReadByte();
                if (act == ActDied) { ReceiveDied(from, uid, r); return; }
                if (target != Me) return;
                if (act == PetCare.ActPet) { PetCare.ReceivePet(from, uid, r); return; }
                if (act == PetCare.ActPetHold) { PetCare.ReceiveHold(from, uid, r); return; }
                if (act == PetCare.ActPetLater) { PetCare.ReceiveLater(from, uid, r); return; }
                var nm = Santhai.npcManger;
                if (nm == null || nm.FollowerList == null) return;
                NPCFollower f = null;
                foreach (var x in nm.FollowerList)
                    if (x != null && (x.UID == uid || (string.IsNullOrEmpty(x.UID) && uid == "KEY:" + x.NPCKey))) { f = x; break; }
                string who = S?.NameOf(new Steamworks.CSteamID(from)) ?? "?";
                if (f == null) { Plugin.Log.LogInfo($"{who} did something to an animal of ours we no longer have ({uid})."); return; }
                var npc = f.NpcCharacter != null ? f.NpcCharacter : nm.FindSceneNPCbyNPCUID(f.UID);
                if (act == ActCollect)
                {
                    f.SpawnResTime = 0f; f.IsSpawned = false;
                    if (npc != null) npc.Spawned = false;
                    var kind = npc != null ? npc : nm.FindNPCObjectResourceByKey(f.NPCKey);
                    Plugin.Log.LogInfo($"{who} collected from our {f.NPCKey} '{f.Name}'.");
                    if (kind != null && kind.DeadAfterSpawn) { nm.RemoveNPCByUID(f.UID); Plugin.Log.LogInfo($"  (that one goes once collected: gone from our list)"); }
                }
                else if (act == ActKill)
                {
                    nm.RemoveNPCByUID(f.UID);
                    if (npc != null && npc.GetComponent<LiveTarget>() == null && npc.GetComponent<StayCopy>() == null) Object.Destroy(npc.gameObject);
                    StaySync.SendNow();
                    Plugin.Log.LogInfo($"{who} killed our {f.NPCKey} '{f.Name}' for meat: gone from our list.");
                }
                else if (act == ActHeal)
                {
                    f.IsSicked = 0f;
                    if (npc != null) npc.IsSicked = 0f;
                    Plugin.Log.LogInfo($"{who} healed our {f.NPCKey} '{f.Name}'.");
                }
                Santhai.RefreshNPCList = true;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Farm animal act: {e.Message}"); }
        }

        // ------------------------------------------------------------------ farm animals are everyone's: handed over

        /// <summary>A farm animal (cow, buffalo, pig, chicken): everyone's in a shared world (not a pet that fights).</summary>
        internal static bool IsShared(NPCCharacter n)
        {
            if (n == null) return false;
            if (n.CanFarm) return true;
            var nm = Santhai.npcManger;
            var kind = nm != null && !string.IsNullOrEmpty(n.NPCKey) ? nm.FindNPCObjectResourceByKey(n.NPCKey) : null;
            return kind != null && kind.CanFarm;
        }

        /// <summary>Which follower-list entry this object stands for (on any machine).</summary>
        internal static string UidOf(NPCCharacter n)
        {
            if (n == null) return null;
            var c = n.GetComponent<StayCopy>();
            if (c != null && !string.IsNullOrEmpty(c.Uid)) return c.Uid;
            var t = n.GetComponent<OwnerTag>();
            if (t != null && !string.IsNullOrEmpty(t.Uid)) return t.Uid;
            if (n.GetComponent<LiveTarget>() != null) return null;
            return string.IsNullOrEmpty(n.UID) ? (string.IsNullOrEmpty(n.NPCKey) ? null : "KEY:" + n.NPCKey) : n.UID;
        }

        /// <summary>Whatever stands for this one here (ours, a copy, someone's live one).</summary>
        internal static Transform FindByUid(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            var scene = SceneManager.GetActiveScene();
            Transform any = null;
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                if (n != null && n.gameObject.scene == scene && UidOf(n) == uid)
                {
                    if (n.GetComponent<LiveTarget>() != null) return n.transform; // the one its rider moves (before one about to go)
                    if (any == null) any = n.transform;
                }
            return any;
        }

        private const byte OpGive = 1, OpGiveAck = 2, OpTake = 3, OpGrant = 4, OpDeny = 5;
        private static readonly Dictionary<string, float> _giving = new Dictionary<string, float>();
        private class Taking { public float At; public Vector3 Pos; public byte Then; public ulong From; public string Name; }
        // what to do with an animal once it is handed to us (it follows us then): ride it, sit on its saddle, plow with it
        private const byte ThenBike = 1, ThenSaddle = 2, ThenPlow = 3;
        private static readonly Dictionary<string, Taking> _taking = new Dictionary<string, Taking>();
        private static readonly List<(NPCCharacter npc, float at, byte then)> _rideSoon = new List<(NPCCharacter, float, byte)>();

        // the map controller's animal we sit on (our copy of it, freed while we ride): it goes when we get off
        private static NPCCharacter _riddenCopy;

        /// <summary>What we sit on now (a saddled animal / a ridden one), or null.</summary>
        internal static NPCCharacter Ridden()
        {
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (p == null) return null;
            for (var t = p.transform.parent; t != null; t = t.parent)
            {
                var n = t.GetComponent<NPCCharacter>();
                if (n != null && !n.IsPlayer) return n;
            }
            return null;
        }

        // the animal plowing for us (the game drives it on our machine, by where we face), and our freed copy of it
        private static NPCCharacter _plowed, _plowCopy;
        private static float _plowStoppedAt = -1f;

        private static bool PlowingNow(NPCCharacter n)
        {
            if (n == null || !n.IsAlive) return false;
            var d = n.GetComponentInChildren<AnimalDiger>();
            return d != null && d.IsDiging;
        }

        /// <summary>We ride it or it plows for us right now (our machine drives it): the map's controller's report of it is not followed.</summary>
        internal static bool SteeredHere(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return false;
            var r = Ridden(); var p = Plowed();
            return (r != null && UidOf(r) == uid) || (p != null && UidOf(p) == uid);
        }

        /// <summary>The animal plowing for us now, or null.</summary>
        internal static NPCCharacter Plowed() => _plowed != null && PlowingNow(_plowed) ? _plowed : null;

        /// <summary>Done plowing: the map's controller runs it again (our freed copy of theirs goes; theirs shows where it stopped).</summary>
        private static void PlowEnded()
        {
            var n = _plowed;
            _plowed = null; _plowStoppedAt = -1f;
            if (n == null) { _plowCopy = null; return; }
            string uid = UidOf(n);
            var f = uid != null ? Find(uid) : null;
            bool follows = f != null && f.SceneStay == "Following";
            if (VillagerSync.Instance != null && uid != null && !follows) VillagerSync.Instance.AllowAgain(uid);
            bool copy = n == _plowCopy && !follows;
            _plowCopy = null;
            Plugin.Log.LogInfo($"Done plowing with {n.NPCKey} ({uid}){(follows ? ": it keeps following us until we let it go" : copy ? ": our copy goes, the map's controller shows theirs where it stopped" : "")}; {PlowHoles.TakeSummary()}.");
            if (copy) Object.Destroy(n.gameObject);
        }

        /// <summary>We got off: our freed copy of the controller's animal goes (theirs shows again where we left it).</summary>
        internal static void RideEnded(NPCCharacter n)
        {
            if (n != null && n == _plowed && !PlowingNow(n)) { PlowEnded(); return; }
            if (n == null || n != _riddenCopy) return;
            _riddenCopy = null;
            Plugin.Log.LogInfo($"Off {n.NPCKey}: our copy goes, the map's controller shows theirs again where we left it.");
            if (VillagerSync.Instance != null) VillagerSync.Instance.AllowAgain(UidOf(n));
            Object.Destroy(n.gameObject);
        }

        /// <summary>Our list says this one follows us now.</summary>
        internal static bool FollowsUs(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return false;
            var f = Find(uid);
            return f != null && f.SceneStay == "Following";
        }

        /// <summary>
        /// The same animal twice in our list (one following us, one "left" somewhere), or a farm animal with no id (the
        /// game made it from a copy - every bought / born one has an id): the extra entry goes, or everyone would see
        /// one more animal (kept for us in that map) - the count went up with every handover.
        /// </summary>
        internal static void CleanList()
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null || !CoopFlow.InSharedWorld) return;
            var list = nm.FollowerList;
            var seen = new Dictionary<string, NPCFollower>();
            List<(NPCFollower f, string why)> drop = null;
            foreach (var f in list)
            {
                if (f == null) continue;
                if (string.IsNullOrEmpty(f.UID))
                {
                    if (f.CanFarm) (drop ??= new List<(NPCFollower, string)>()).Add((f, "with no id (made from a copy)"));
                    continue;
                }
                if (!seen.TryGetValue(f.UID, out var have)) { seen[f.UID] = f; continue; }
                // the one following us stays (else the first)
                var extra = have.SceneStay != "Following" && f.SceneStay == "Following" ? have : f;
                if (extra == have) seen[f.UID] = f;
                (drop ??= new List<(NPCFollower, string)>()).Add((extra, "twice"));
            }
            if (drop == null) return;
            foreach (var (f, why) in drop)
            {
                list.Remove(f);
                Plugin.Log.LogInfo($"Our list had {f.NPCKey} '{f.Name}' ({(string.IsNullOrEmpty(f.UID) ? "-" : f.UID)}) {why}: the extra one ({f.SceneStay}) is taken off.");
            }
            Santhai.RefreshNPCList = true;
            StaySync.SendNow();
        }

        private static NPCFollower Find(string uid)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null) return null;
            foreach (var x in nm.FollowerList)
                if (x != null && (x.UID == uid || (string.IsNullOrEmpty(x.UID) && uid == "KEY:" + x.NPCKey))) return x;
            return null;
        }

        /// <summary>The real one of ours (not a copy) standing here.</summary>
        private static NPCCharacter OurOneHere(NPCFollower f, string uid)
        {
            if (f != null && f.NpcCharacter != null && f.NpcCharacter.GetComponent<StayCopy>() == null) return f.NpcCharacter;
            var scene = SceneManager.GetActiveScene();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true)) // (also one hidden while the map's controller shows it)
                if (n != null && n.gameObject.scene == scene && n.UID == uid && n.GetComponent<StayCopy>() == null && n.GetComponent<LiveTarget>() == null &&
                    !n.transform.root.name.StartsWith("SanthaiCoop")) return n;
            return null;
        }

        private static void SendHand(ulong target, byte op, string uid, System.Action<BinaryWriter> more = null)
        {
            var s = S;
            if (s == null || !s.InLobby) return;
            using var w = Protocol.BeginOwned(MsgType.AnimalHand, s.Me.m_SteamID, out var ms);
            w.Write(target); w.Write(op); w.Write(uid);
            more?.Invoke(w);
            w.Flush();
            var bytes = ms.ToArray();
            if (target == s.Me.m_SteamID) ReceiveHand(s.Me.m_SteamID, bytes); // (the host's own never comes back)
            else s.SendOwned(bytes, reliable: true);
        }

        // what an animal is (its state in the list), as plain fields: hunger, age, milk / eggs, sickness...
        private static readonly string[] NotCarried = { "UID", "SceneStay", "SceneKey", "NpcCharacter", "GameTimeTmp" };

        private static void WriteState(BinaryWriter w, NPCFollower f)
        {
            var list = new List<System.Reflection.FieldInfo>();
            foreach (var fi in typeof(NPCFollower).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public))
                if (System.Array.IndexOf(NotCarried, fi.Name) < 0) list.Add(fi);
            w.Write((ushort)list.Count);
            foreach (var fi in list)
            {
                w.Write(fi.Name);
                object v = fi.GetValue(f);
                switch (v)
                {
                    case float x: w.Write((byte)1); w.Write(x); break;
                    case int x: w.Write((byte)2); w.Write(x); break;
                    case long x: w.Write((byte)3); w.Write(x); break;
                    case bool x: w.Write((byte)4); w.Write(x); break;
                    case string x: w.Write((byte)5); w.Write(x); break;
                    case string[] x: w.Write((byte)6); w.Write((ushort)x.Length); foreach (var e in x) w.Write(e ?? ""); break;
                    default: w.Write((byte)0); break;
                }
            }
        }

        private static void ReadState(BinaryReader r, NPCFollower f)
        {
            int n = r.ReadUInt16();
            for (int i = 0; i < n; i++)
            {
                string name = r.ReadString();
                byte type = r.ReadByte();
                object v = null;
                switch (type)
                {
                    case 1: v = r.ReadSingle(); break;
                    case 2: v = r.ReadInt32(); break;
                    case 3: v = r.ReadInt64(); break;
                    case 4: v = r.ReadBoolean(); break;
                    case 5: v = r.ReadString(); break;
                    case 6: { int c = r.ReadUInt16(); var a = new string[c]; for (int j = 0; j < c; j++) a[j] = r.ReadString(); v = a; break; }
                }
                if (v == null) continue;
                var fi = typeof(NPCFollower).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                if (fi != null && fi.FieldType == v.GetType() && System.Array.IndexOf(NotCarried, name) < 0) fi.SetValue(f, v);
            }
        }

        /// <summary>
        /// A friend's farm animals left in maps go to the host's list (the world's, there even when the friend is
        /// away); it says when it has them, then they leave ours. (Not in the houses: those are each player's own.)
        /// </summary>
        private static void GiveToHost()
        {
            var s = S;
            var nm = Santhai.npcManger;
            if (s == null || s.IsHost || nm == null || nm.FollowerList == null) return;
            foreach (var f in nm.FollowerList.ToArray())
            {
                if (f == null || !f.CanFarm || string.IsNullOrEmpty(f.UID) || string.IsNullOrEmpty(f.SceneStay) || f.SceneStay == "Following") continue;
                if (HomeMaps.IsHouseScene(f.SceneStay)) continue;
                if (_plowed != null && UidOf(_plowed) == f.UID) continue; // (plowing for us: handed over when it's done)
                if (_giving.TryGetValue(f.UID, out float at) && Time.unscaledTime - at < 8f) continue;
                _giving[f.UID] = Time.unscaledTime;
                var here = OurOneHere(f, f.UID);
                Vector2 pos = here != null ? (Vector2)here.transform.position : Vector2.zero;
                SendHand(s.HostId.m_SteamID, OpGive, f.UID, w =>
                {
                    w.Write(f.NPCKey ?? ""); w.Write(f.SceneStay); w.Write(f.SceneKey ?? ""); w.Write(pos.x); w.Write(pos.y);
                    WriteState(w, f);
                });
                Plugin.Log.LogInfo($"Handing our {f.NPCKey} '{f.Name}' left in {f.SceneStay} to the host (farm animals are everyone's).");
            }
        }

        /// <summary>Calling (or riding) a farm animal someone else has: they hand it over, then it follows us.</summary>
        internal static void RequestTake(NPCCharacter npc, ulong holder, string uid, bool ride, byte then = 0)
        {
            var nm = Santhai.npcManger;
            Santhai.HUD.NPCCloseAll();
            if (nm == null || npc == null) return;
            if (nm.GetFollowCount() >= nm.CanFollowingCount)
            {
                Santhai.AddActionText(Lang.T("ผู้ติดตามเต็มแล้ว", "Your followers are full"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                return;
            }
            if (_taking.TryGetValue(uid, out var t) && Time.unscaledTime - t.At < 5f) return;
            if (then == 0 && ride) then = ThenBike;
            _taking[uid] = new Taking { At = Time.unscaledTime, Pos = npc.transform.position, Then = then, From = holder, Name = npc.Name };
            SendHand(holder, OpTake, uid);
            string why = then == ThenPlow ? " to plow with it" : then != 0 ? " to ride it" : "";
            Plugin.Log.LogInfo($"Asking {S?.InGameName(holder)} for their {npc.NPCKey} (farm animals are everyone's){why}.");
        }

        private static void TakeTimeouts()
        {
            if (_taking.Count > 0)
            {
                List<string> old = null;
                foreach (var kv in _taking) if (Time.unscaledTime - kv.Value.At > 6f) (old ??= new List<string>()).Add(kv.Key);
                if (old != null)
                    foreach (var uid in old)
                    {
                        var t = _taking[uid];
                        _taking.Remove(uid);
                        Santhai.AddActionText(Lang.T($"{t.Name}: {S?.InGameName(t.From)} ไม่ตอบ", $"{t.Name}: no answer from {S?.InGameName(t.From)}"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                        Plugin.Log.LogInfo($"No answer from {S?.InGameName(t.From)} about {uid}.");
                    }
            }
            for (int i = _rideSoon.Count - 1; i >= 0; i--)
            {
                var (npc, at, then) = _rideSoon[i];
                if (Time.unscaledTime < at) continue;
                _rideSoon.RemoveAt(i);
                if (npc == null) continue;
                try
                {
                    if (then == ThenBike)
                    {
                        var bike = npc.GetComponent<Bike>() ?? npc.GetComponentInChildren<Bike>();
                        if (bike != null) bike.Driving();
                    }
                    else
                    {
                        var dig = npc.GetComponentInChildren<AnimalDiger>();
                        if (dig != null) { if (then == ThenSaddle) dig.Carry(); else dig.DigingRun(); }
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Ride / plow: {e.Message}"); }
            }
        }

        internal static void ReceiveHand(ulong from, byte[] data)
        {
            try
            {
                var s = S;
                if (s == null) return;
                using var r = Protocol.OpenPayload(data);
                ulong target = r.ReadUInt64(); byte op = r.ReadByte(); string uid = r.ReadString();
                if (target != s.Me.m_SteamID) return;
                var nm = Santhai.npcManger;
                if (nm == null || nm.FollowerList == null) return;
                string who = s.InGameName(from);
                switch (op)
                {
                    case OpGive:
                    {
                        string key = r.ReadString(), scene = r.ReadString(), sceneKey = r.ReadString();
                        var pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                        var f = Find(uid);
                        if (f == null)
                        {
                            f = new NPCFollower();
                            ReadState(r, f);
                            f.UID = uid; f.NPCKey = key; f.SceneStay = scene; f.SceneKey = sceneKey;
                            if (Santhai.timer != null) f.GameTimeTmp = Santhai.timer.GameTime;
                            nm.FollowerList.Add(f);
                            Santhai.RefreshNPCList = true;
                            if (!Santhai.IsLoadingScene && Santhai.sceneLoader != null && Santhai.sceneLoader.SceneLoaded == scene && Santhai.sceneLoader.SceneKey == sceneKey)
                                Bring(f, pos, follow: false);
                            StaySync.SendNow();
                            Plugin.Log.LogInfo($"{who} handed us their {key} '{f.Name}' left in {scene} (kept with the world).");
                        }
                        SendHand(from, OpGiveAck, uid);
                        break;
                    }
                    case OpGiveAck:
                    {
                        _giving.Remove(uid);
                        var f = Find(uid);
                        if (f == null) break;
                        // called to follow us again meanwhile: the host lets go of the one it just took (ours goes on)
                        if (f.SceneStay == "Following") { SendHand(from, OpTake, uid); break; }
                        var here = OurOneHere(f, uid);
                        nm.RemoveNPCByUID(f.UID);
                        Santhai.RefreshNPCList = true;
                        if (here != null)
                        {
                            // it stays standing here: now the host's (kept like anyone else's)
                            here.CanSaveData = false;
                            var sc = here.gameObject.AddComponent<StayCopy>();
                            sc.Owner = from; sc.Uid = uid;
                            var ot = OwnerTag.Put(here.gameObject, from); if (ot != null) ot.Uid = uid;
                            StaySync.KeepAs(uid, here);
                        }
                        StaySync.SendNow();
                        Plugin.Log.LogInfo($"The host has our {f.NPCKey} '{f.Name}' now (left in {f.SceneStay}).");
                        break;
                    }
                    case OpTake:
                    {
                        var f = Find(uid);
                        if (f == null) { SendHand(from, OpDeny, uid, w => w.Write("")); break; }
                        if (f.SceneStay == "Following") { SendHand(from, OpDeny, uid, w => w.Write(s.InGameName(s.Me.m_SteamID))); break; }
                        var here = OurOneHere(f, uid);
                        nm.RemoveNPCByUID(f.UID);
                        Santhai.RefreshNPCList = true;
                        if (here != null) { VillagerSync.Instance?.Forget(here); Object.Destroy(here.gameObject); }
                        StaySync.SendNow();
                        SendHand(from, OpGrant, uid, w => { w.Write(f.NPCKey ?? ""); WriteState(w, f); });
                        Plugin.Log.LogInfo($"Handed our {f.NPCKey} '{f.Name}' to {who}: it follows them now.");
                        break;
                    }
                    case OpGrant:
                    {
                        string key = r.ReadString();
                        _taking.TryGetValue(uid, out var t);
                        _taking.Remove(uid);
                        if (Find(uid) != null) break;
                        var f = new NPCFollower();
                        ReadState(r, f);
                        f.UID = uid; f.NPCKey = key; f.SceneStay = "Following"; f.SceneKey = "Following";
                        if (Santhai.timer != null) f.GameTimeTmp = Santhai.timer.GameTime;
                        nm.FollowerList.Add(f);
                        var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                        Vector3 at = t != null ? t.Pos : player != null ? player.transform.position : Vector3.zero;
                        var npc = Bring(f, at, follow: true);
                        StaySync.SendNow();
                        Santhai.RefreshNPCList = true;
                        if (Santhai.HUD != null && Santhai.HUD.NPCLists != null) Santhai.HUD.NPCLists.OnChanged();
                        if (npc != null && t != null && t.Then != 0) _rideSoon.Add((npc, Time.unscaledTime + 0.3f, t.Then));
                        Plugin.Log.LogInfo($"{who} handed us their {key} '{f.Name}': it follows us now.");
                        break;
                    }
                    case OpDeny:
                    {
                        string follows = r.ReadString();
                        _taking.TryGetValue(uid, out var t);
                        _taking.Remove(uid);
                        string name = t != null ? t.Name : uid;
                        Santhai.AddActionText(string.IsNullOrEmpty(follows) ? Lang.T($"{name} ไม่อยู่แล้ว", $"{name} isn't here anymore") : Lang.T($"{name}กำลังติดตาม{follows}อยู่", $"{name} is following {follows}"),
                            Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                        Plugin.Log.LogInfo($"{who} can't hand over {uid}: {(string.IsNullOrEmpty(follows) ? "gone" : "it follows " + follows)}.");
                        break;
                    }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Farm animal handover: {e.Message}"); }
        }

        /// <summary>Our own one of a list entry, standing here (whatever stood for it here before goes).</summary>
        private static NPCCharacter Bring(NPCFollower f, Vector3 at, bool follow)
        {
            var nm = Santhai.npcManger;
            var scene = SceneManager.GetActiveScene();
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true))
            {
                if (n == null || n.gameObject.scene != scene || n.GetComponent<LiveTarget>() != null || UidOf(n) != f.UID) continue;
                if (n.gameObject.activeInHierarchy) at = n.transform.position;
                StaySync.Forget(f.UID);
                VillagerSync.Instance?.Forget(n);
                Object.Destroy(n.gameObject);
            }
            if (at == Vector3.zero && Santhai.playerManager != null && Santhai.playerManager.Player != null) at = Santhai.playerManager.Player.transform.position;
            var prefab = nm.FindNPCObjectResourceByKey(f.NPCKey);
            if (prefab == null) { var t = GameTemplates.Find(f.NPCKey); if (t != null) prefab = t.GetComponent<NPCCharacter>(); }
            if (prefab == null) { Plugin.Log.LogWarning($"No {f.NPCKey} to put here (no prefab): it is in our list, it shows after the next map load."); return null; }
            var npc = Object.Instantiate(prefab, at, Quaternion.identity);
            npc.Name = prefab.Name;
            npc.OnLoad(f);
            npc.Spawned = f.IsSpawned;
            f.NpcCharacter = npc;
            if (follow)
            {
                var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                var ai = npc.GetComponent<AIController>();
                if (ai != null && player != null) ai.SetLeader(player.gameObject);
                npc.SceneStay = "Following";
                nm.AddNPC(npc, "Following", "Following");
            }
            else nm.AddNPC(npc, npc.SceneStay, npc.SceneUID);
            npc.gameObject.SendMessageUpwards("OnBorn", SendMessageOptions.DontRequireReceiver);
            return npc;
        }

        // ------------------------------------------------------------------ troughs

        private class Trough { public float Level, Max, Pending, LocalUntil; public bool Seeded; }
        private static readonly Dictionary<string, Trough> _levels = new Dictionary<string, Trough>();
        private static readonly HashSet<string> _seeded = new HashSet<string>(); // asked to start from ours (this map visit)
        private static int _seedScene = -1;
        private static bool _dirty;
        private static float _nextSave, _nextBroadcast;
        private static string _world = "";
        private static int _inside; // our own writes to a trough (not a feed / an eat)

        // (pens of the same kind are one scene: the building's key tells them apart)
        private static string KeyOf(PetingObject p) =>
            StaySync.HereMap + "|" + Mathf.RoundToInt(p.transform.position.x) + "," + Mathf.RoundToInt(p.transform.position.y);

        /// <summary>The food tank of an upgraded pen (fills its trough by itself): one level for everyone too.</summary>
        private static string TankKeyOf(AutoPetting a) =>
            "tank|" + StaySync.HereMap + "|" + Mathf.RoundToInt(a.transform.position.x) + "," + Mathf.RoundToInt(a.transform.position.y);

        /// <summary>A trough key from before pens were told apart ("pigfarm|x,y" for "pigfarm#key|x,y").</summary>
        private static string OldKeyOf(string key)
        {
            if (key.StartsWith("tank|")) return null;
            int hash = key.IndexOf('#'), bar = key.IndexOf('|');
            return hash > 0 && bar > hash ? key.Substring(0, hash) + key.Substring(bar) : null;
        }

        /// <summary>Whose map this is: their trough level is where it starts (the host for everyone's maps).</summary>
        private static bool WeOwnThisMap()
        {
            HomeMaps.SceneOf(HomeMaps.Current, out ulong o);
            var s = S;
            if (s == null) return false;
            return o == 0 ? s.IsHost : o == Me;
        }

        private static void Troughs()
        {
            var s = S;
            var sc = SceneManager.GetActiveScene();
            if (sc.handle != _seedScene) { _seedScene = sc.handle; _seeded.Clear(); }
            var all = Object.FindObjectsOfType<PetingObject>();
            if (all.Length == 0) { if (s.IsHost) Broadcast(false); return; }
            foreach (var p in all)
            {
                if (p == null) continue;
                string key = KeyOf(p);
                _levels.TryGetValue(key, out var t);
                if (t != null && t.Seeded)
                {
                    if (Mathf.Abs(p.FoodHas - t.Level) > 0.001f) { _inside++; try { p.FoodHas = t.Level; } finally { _inside--; } }
                    if (t.Max <= 0f && p.FoodHasMax > 0f) t.Max = p.FoodHasMax;
                    continue;
                }
                // not started yet: the map's owner gives their level (once the game has read it from their save)
                if (!WeOwnThisMap() || Time.timeSinceLevelLoad < 4f || !_seeded.Add(key)) continue;
                if (s.IsHost) Seed(key, p.FoodHas, p.FoodHasMax);
                else Send(MsgType.TroughSeed, key, p.FoodHas, p.FoodHasMax);
            }
            foreach (var a in Object.FindObjectsOfType<AutoPetting>())
            {
                if (a == null) continue;
                string key = TankKeyOf(a);
                _levels.TryGetValue(key, out var t);
                if (t != null && t.Seeded)
                {
                    if (Mathf.Abs(a.Value - t.Level) > 0.001f) { _inside++; try { a.Value = t.Level; } finally { _inside--; } }
                    if (t.Max <= 0f && a.ValueMax > 0f) t.Max = a.ValueMax;
                    continue;
                }
                if (!WeOwnThisMap() || Time.timeSinceLevelLoad < 4f || !_seeded.Add(key)) continue;
                if (s.IsHost) Seed(key, a.Value, a.ValueMax);
                else Send(MsgType.TroughSeed, key, a.Value, a.ValueMax);
            }
            if (s.IsHost) Broadcast(false);
        }

        private static void Send(MsgType type, string key, float value, float max)
        {
            var s = S;
            using var w = Protocol.BeginOwned(type, s.Me.m_SteamID, out var ms);
            w.Write(key); w.Write(value); w.Write(max);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>A trough here changed by the game (filled, or animals ate): one level for everyone.</summary>
        private static void Changed(PetingObject p, float delta)
        {
            if (p != null) ChangedKey(KeyOf(p), delta, p.FoodHasMax);
        }

        private static void ChangedKey(string key, float delta, float max)
        {
            var s = S;
            if (s == null || !s.InLobby || !CoopFlow.InSharedWorld || Mathf.Abs(delta) < 0.0001f) return;
            if (s.IsHost) { Apply(key, delta, max); return; }
            if (_levels.TryGetValue(key, out var t) && t.Seeded)
            {
                t.Level = Mathf.Clamp(t.Level + delta, 0f, t.Max > 0f ? t.Max : max);
                t.LocalUntil = Time.unscaledTime + 1.5f; // (a level from the host sent before it got this would undo it)
            }
            Send(MsgType.TroughDelta, key, delta, max);
        }

        internal static void ReceiveTrough(ulong from, byte[] data, bool seed)
        {
            try
            {
                var s = S;
                if (s == null || !s.IsHost) return;
                using var r = Protocol.OpenPayload(data);
                string key = r.ReadString(); float v = r.ReadSingle(); float max = r.ReadSingle();
                if (seed) Seed(key, v, max); else Apply(key, v, max);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Trough: {e.Message}"); }
        }

        private static Trough Get(string key, float max)
        {
            if (!_levels.TryGetValue(key, out var t))
            {
                string old = OldKeyOf(key);
                if (old != null && _levels.TryGetValue(old, out t))
                {
                    _levels.Remove(old);
                    _dirty = true;
                    Plugin.Log.LogInfo($"Trough {old} is {key} now (pens of the same kind are told apart).");
                }
                else t = new Trough();
                _levels[key] = t;
            }
            if (max > 0f) t.Max = max;
            return t;
        }

        /// <summary>Host: the level starts from the map owner's.</summary>
        private static void Seed(string key, float level, float max)
        {
            var t = Get(key, max);
            if (t.Seeded) return;
            t.Level = Mathf.Clamp(level + t.Pending, 0f, t.Max > 0f ? t.Max : float.MaxValue);
            t.Pending = 0f; t.Seeded = true;
            _dirty = true; _nextBroadcast = 0f;
            Plugin.Log.LogInfo($"Trough {key}: starts at {t.Level:0.#}/{t.Max:0.#}.");
        }

        /// <summary>Host: a change to a trough's level.</summary>
        private static void Apply(string key, float delta, float max)
        {
            var t = Get(key, max);
            if (!t.Seeded) { t.Pending += delta; return; }
            t.Level = Mathf.Clamp(t.Level + delta, 0f, t.Max > 0f ? t.Max : float.MaxValue);
            _dirty = true; _nextBroadcast = 0f;
        }

        /// <summary>Host: every level, on change (and now and then for whoever came in since).</summary>
        private static void Broadcast(bool force)
        {
            var s = S;
            if (s == null || !s.IsHost || s.Peers.Count == 0) return;
            if (!force && Time.unscaledTime < _nextBroadcast) return;
            _nextBroadcast = Time.unscaledTime + 10f;
            int n = 0;
            foreach (var t in _levels.Values) if (t.Seeded) n++;
            using var w = Protocol.BeginOwned(MsgType.TroughLevel, s.Me.m_SteamID, out var ms);
            w.Write(n);
            foreach (var kv in _levels) if (kv.Value.Seeded) { w.Write(kv.Key); w.Write(kv.Value.Level); w.Write(kv.Value.Max); }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveLevels(ulong owner, byte[] data)
        {
            try
            {
                var s = S;
                if (s == null || s.IsHost || owner != s.HostId.m_SteamID) return;
                using var r = Protocol.OpenPayload(data);
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    string key = r.ReadString(); float level = r.ReadSingle(); float max = r.ReadSingle();
                    var t = Get(key, max);
                    if (t.Seeded && Time.unscaledTime < t.LocalUntil) continue; // our own change is on its way to the host
                    t.Level = level; t.Seeded = true;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Trough levels: {e.Message}"); }
        }

        // ------------------------------------------------------------------ host: kept with the world

        private static string StoreFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "troughs.txt");

        private static void TrackWorld()
        {
            var s = S;
            string world = s != null && s.InLobby && s.IsHost ? MpWorlds.CurrentWorldUid ?? "" : "";
            if (world == _world)
            {
                if (_dirty && !string.IsNullOrEmpty(_world) && Time.unscaledTime >= _nextSave) { _nextSave = Time.unscaledTime + 30f; Save(); }
                return;
            }
            if (!string.IsNullOrEmpty(_world)) Save();
            _world = world;
            if (string.IsNullOrEmpty(world)) return;
            _levels.Clear();
            string file = StoreFile(world);
            if (!File.Exists(file)) return;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                foreach (var line in File.ReadAllLines(file))
                {
                    var f = line.Split('\t');
                    if (f.Length < 3) continue;
                    var t = new Trough { Seeded = true };
                    float.TryParse(f[1], NumberStyles.Float, ci, out t.Level);
                    float.TryParse(f[2], NumberStyles.Float, ci, out t.Max);
                    _levels[f[0]] = t;
                }
                Plugin.Log.LogInfo($"Loaded {_levels.Count} feeding trough level(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load troughs: {e.Message}"); }
        }

        private static void Save()
        {
            if (string.IsNullOrEmpty(_world) || MpWorlds.WorldOf(_world) == null) return;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                var lines = new List<string>();
                foreach (var kv in _levels) if (kv.Value.Seeded) lines.Add(kv.Key + "\t" + kv.Value.Level.ToString(ci) + "\t" + kv.Value.Max.ToString(ci));
                Directory.CreateDirectory(MpWorlds.WorldDir(_world));
                string file = StoreFile(_world);
                File.WriteAllLines(file + ".tmp", lines);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                _dirty = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save troughs: {e.Message}"); }
        }

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Collecting milk / eggs from someone's animal: the items are ours, their animal is told.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Havest))]
            private static void BeforeCollect(NPCCharacter __instance, out string __state)
            {
                __state = OthersAnimal(__instance, out ulong owner, out string uid) ? owner + "\n" + uid : null;
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Havest))]
            private static void AfterCollect(NPCCharacter __instance, string __state)
            {
                if (__state == null) return;
                var p = __state.Split('\n');
                ulong owner = ulong.Parse(p[0]);
                _collectedAt[K(owner, p[1])] = Time.unscaledTime;
                SendAct(owner, p[1], ActCollect);
                Plugin.Log.LogInfo($"Collected from {S?.NameOf(new Steamworks.CSteamID(owner))}'s {__instance.NPCKey} (told them).");
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Heal))]
            private static void AfterHeal(NPCCharacter __instance)
            {
                if (!OthersAnimal(__instance, out ulong owner, out string uid)) return;
                SendAct(owner, uid, ActHeal);
                Plugin.Log.LogInfo($"Healed {S?.NameOf(new Steamworks.CSteamID(owner))}'s {__instance.NPCKey} (told them).");
            }

            /// <summary>
            /// A farm animal left in a map is everyone's: anyone kills it for meat (the meat is theirs, whoever had it in
            /// their list loses it). Someone's pet / person, or anything following someone: only its owner.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.KillForMeat))]
            private static bool BeforeKill(NPCCharacter __instance, out KillInfo __state)
            {
                __state = null;
                if (!CoopFlow.InSharedWorld || __instance == null) return true;
                var k = new KillInfo { Key = __instance.NPCKey, At = __instance.transform.position, Uid = UidOf(__instance) };
                try { k.Before = WorldObjectSync.RemainsBefore(__instance); } catch { }
                bool stayer = OthersAnimal(__instance, out ulong owner, out string uid);
                if (!stayer && !IsOthersAny(__instance, out owner)) { __state = k; return true; }
                bool following = __instance.GetComponent<LiveTarget>() != null;
                if (stayer && !following) { StaySync.HolderOf(uid, out following); }
                string who = S != null ? S.InGameName(owner) : "?";
                if (stayer && !following && IsShared(__instance)) { k.Owner = owner; k.Uid = uid; k.Tell = true; __state = k; return true; }
                Santhai.ResetOptions();
                string text = following ? Lang.T($"{__instance.Name}กำลังติดตาม{who}อยู่", $"{Lang.Npc(__instance)} is following {who}")
                    : Lang.T($"{__instance.Name} เป็นของ {who} - เจ้าของเท่านั้นที่ทำได้", $"{Lang.Npc(__instance)} is {who}'s. Only the owner can do that");
                Santhai.AddActionText(text, Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                return false;
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.KillForMeat))]
            private static void AfterKill(NPCCharacter __instance, KillInfo __state)
            {
                if (__state == null) return;
                try
                {
                    if (__state.Tell)
                    {
                        SendAct(__state.Owner, __state.Uid, ActKill);
                        Plugin.Log.LogInfo($"Killed {S?.InGameName(__state.Owner)}'s {__state.Key} for meat (told them).");
                    }
                    TellDied(__instance, __state);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Animal killed: {e.Message}"); }
            }

            /// <summary>Riding an animal: a farm animal someone else has is handed to us first; ours left here (that the map's controller runs) comes along.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(Bike), nameof(Bike.Driving))]
            private static bool BeforeRide(Bike __instance)
            {
                // (the riding part can sit below the animal itself)
                var n = __instance != null ? __instance.GetComponentInParent<NPCCharacter>() : null;
                if (n == null && __instance != null) n = __instance.GetComponentInChildren<NPCCharacter>();
                return RideStart(n, ThenBike);
            }

            /// <summary>
            /// Plowing (the buffalo's "plow the field"): the game walks the animal the way the presser faces, digs plant
            /// holes and clears the ground - all on the presser's machine. We free our copy of it from the map's controller
            /// so the game can drive it here, and show it live to the others; the holes and broken ground go to everyone
            /// the usual ways (placed objects, world objects). Not one someone else has with them.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(AnimalDiger), nameof(AnimalDiger.DigingRun))]
            private static bool BeforePlow(AnimalDiger __instance, out NPCCharacter __state)
            {
                __state = null;
                try
                {
                    if (__instance == null || !CoopFlow.InSharedWorld) return true;
                    var n = __instance.Character != null ? __instance.Character : __instance.GetComponentInParent<NPCCharacter>();
                    if (n == null) return true;
                    bool field = Santhai.SceneConfig != null && Santhai.SceneConfig.CanPlant && __instance.AI != null;
                    var lt = n.GetComponent<LiveTarget>();
                    ulong owner = lt != null ? lt.Owner : 0; string uid = null;
                    if (owner == 0) OthersAnimal(n, out owner, out uid);
                    if (owner != 0 && owner != Me)
                    {
                        bool following = lt != null;
                        if (!following && uid != null) StaySync.HolderOf(uid, out following);
                        string who = S != null ? S.InGameName(owner) : "?";
                        // someone else's farm animal: handed to us first (it follows us), then it plows for us
                        if (field && !following && uid != null && IsShared(n))
                        {
                            VillagerSync.Instance?.EndHold(n);
                            RequestTake(n, owner, uid, ride: false, then: ThenPlow);
                            return false;
                        }
                        Santhai.HUD.NPCCloseAll();
                        Santhai.AddActionText(following ? Lang.T($"{n.Name}กำลังติดตาม{who}อยู่", $"{Lang.Npc(n)} is following {who}")
                            : field ? Lang.T($"{n.Name} เป็นของ {who} - เจ้าของเท่านั้นที่ทำได้", $"{Lang.Npc(n)} is {who}'s. Only the owner can do that")
                            : Lang.T($"{n.Name} ไถได้เฉพาะในนา", $"{Lang.Npc(n)} can only plow in a rice field"),
                            Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                        Plugin.Log.LogInfo($"Not plowing with {n.NPCKey}: {(following ? who + " has it with them" : field ? "it is " + who + "'s" : "not a field")}.");
                        return false;
                    }
                    if (!field)
                    {
                        Plugin.Log.LogInfo($"Plowing with {n.NPCKey}: the game doesn't plow in {SceneManager.GetActiveScene().name} (not a field).");
                        return true;
                    }
                    VillagerSync.Instance?.EndHold(n); // (talking to it held it still: it couldn't move, the plowing stopped)
                    var vs = VillagerSync.Instance;
                    if (vs != null && vs.IsPuppet(n))
                    {
                        if (VillagerSync.IsCopy(n)) _plowCopy = n;
                        vs.Forget(n);
                        __state = n;
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Plowing: {e.Message}"); }
                return true;
            }

            /// <summary>
            /// It plows: the game let it go into the map first; it follows us again right away, while it plows and after,
            /// until we let it go ourselves (as in the game, where it stays with us). Shown live to the others meanwhile.
            /// </summary>
            [HarmonyPostfix, HarmonyPatch(typeof(AnimalDiger), nameof(AnimalDiger.DigingRun))]
            private static void AfterPlow(AnimalDiger __instance, NPCCharacter __state)
            {
                try
                {
                    if (__instance == null || !CoopFlow.InSharedWorld) return;
                    var n = __instance.Character != null ? __instance.Character : __instance.GetComponentInParent<NPCCharacter>();
                    if (n != null && __instance.IsDiging)
                    {
                        if (_plowed != null && _plowed != n) PlowEnded();
                        _plowed = n; _plowStoppedAt = -1f;
                        string uid = UidOf(n);
                        var f = uid != null ? Find(uid) : null;
                        var nm = Santhai.npcManger;
                        var minion = n.GetComponent<NPCMinion>();
                        var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                        if (f != null && f.SceneStay != "Following" && minion != null && player != null && nm != null && nm.GetFollowCount() < nm.CanFollowingCount)
                            minion.SetFollow(player.gameObject);
                        f = uid != null ? Find(uid) : null;
                        bool follows = f != null && f.SceneStay == "Following";
                        Plugin.Log.LogInfo($"Plowing with {n.NPCKey} ({uid}){(n == _plowCopy ? " (our copy of the map controller's one)" : "")}: the game drives it here, shown live to the others; " +
                                           (follows ? "it follows us (until we let it go)." : f == null ? "not in our list (it can't follow us)." : "it couldn't follow us (followers full?)."));
                        return;
                    }
                    // it didn't start (the game said no): the map's controller runs it again
                    if (__state != null)
                    {
                        string uid = UidOf(__state);
                        if (VillagerSync.Instance != null && uid != null) VillagerSync.Instance.AllowAgain(uid);
                        if (__state == _plowCopy) { _plowCopy = null; Object.Destroy(__state.gameObject); }
                        Plugin.Log.LogInfo($"Plowing with {__state.NPCKey} didn't start: the map's controller runs it again.");
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Plowing: {e.Message}"); }
            }

            /// <summary>On the saddle now: left / right walk it (see <see cref="SaddleSteer"/>).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(AnimalDiger), nameof(AnimalDiger.Carry))]
            private static void AfterCarry(AnimalDiger __instance)
            {
                try { SaddleSteer.Attach(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Saddle steering: {e.Message}"); }
            }

            /// <summary>Getting on a saddled animal (the buffalo): the same as riding (the game calls this one for it).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(AnimalDiger), nameof(AnimalDiger.Carry))]
            private static bool BeforeCarry(AnimalDiger __instance)
            {
                if (__instance == null) return true;
                var n = __instance.Character != null ? __instance.Character : __instance.GetComponentInParent<NPCCharacter>();
                return SaddleStart(n);
            }

            /// <summary>
            /// The saddle (the buffalo): like riding - it comes with us. Someone else's farm animal is handed to us first,
            /// ours left here follows us; it keeps following us after we get off, until we let it go (as in the game,
            /// where it stays with us). The game moves it itself while we sit on it (it can't be steered).
            /// </summary>
            private static bool SaddleStart(NPCCharacter n)
            {
                if (n == null || !CoopFlow.InSharedWorld) return true;
                try { VillagerSync.Instance?.EndHold(n); } catch { }
                return RideStart(n, ThenSaddle);
            }

            private static bool RideStart(NPCCharacter n, byte then)
            {
                try
                {
                    if (n == null || !CoopFlow.InSharedWorld) return true;
                    Plugin.Log.LogInfo($"Getting on {n.NPCKey} ({UidOf(n)}).");
                    var lt = n.GetComponent<LiveTarget>();
                    ulong owner = lt != null ? lt.Owner : 0; string uid = null;
                    if (owner == 0) OthersAnimal(n, out owner, out uid);
                    if (owner != 0 && owner != Me)
                    {
                        bool following = lt != null;
                        if (!following && uid != null) StaySync.HolderOf(uid, out following);
                        string who = S != null ? S.InGameName(owner) : "?";
                        if (!following && uid != null && IsShared(n)) { VillagerSync.Instance?.EndHold(n); RequestTake(n, owner, uid, ride: true, then: then); return false; }
                        Santhai.HUD.NPCCloseAll();
                        Santhai.AddActionText(following ? Lang.T($"{n.Name}กำลังติดตาม{who}อยู่", $"{Lang.Npc(n)} is following {who}")
                            : Lang.T($"{n.Name} เป็นของ {who} - เจ้าของเท่านั้นที่ทำได้", $"{Lang.Npc(n)} is {who}'s. Only the owner can do that"),
                            Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                        return false;
                    }
                    // ours, left here, and the map's controller moves it on our screen: it comes with us (we move it then)
                    var vs = VillagerSync.Instance;
                    if (vs != null && vs.IsPuppet(n))
                    {
                        vs.Forget(n);
                        var minion = n.GetComponent<NPCMinion>();
                        var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                        if (minion != null && player != null) minion.SetFollow(player.gameObject);
                        Plugin.Log.LogInfo($"Riding our {n.NPCKey} left here: it follows us now (we move it).");
                    }
                    else if (lt == null && n.GetComponent<StayCopy>() == null)
                    {
                        // ours standing here (we run this map): it follows us while ridden, so everyone sees it move
                        // with us under us (not as a villager sent a few times a second, held still when touched)
                        var f = Find(UidOf(n));
                        var minion = n.GetComponent<NPCMinion>();
                        var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                        if (f != null && f.SceneStay != "Following" && minion != null && player != null)
                        {
                            minion.SetFollow(player.gameObject);
                            Plugin.Log.LogInfo($"Riding our {n.NPCKey} '{f.Name}': it follows us now (everyone sees it under us).");
                        }
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Ride: {e.Message}"); }
                return true;
            }

            private static bool IsOthersAny(NPCCharacter n, out ulong owner)
            {
                owner = StaySync.StayOwner(n);
                if (owner == 0) { var lt = n.GetComponent<LiveTarget>(); if (lt != null) owner = lt.Owner; }
                return owner != 0 && owner != Me && CoopFlow.InSharedWorld;
            }

            private static readonly AccessTools.FieldRef<NPCCounter, LevelConfig> CounterConfig = AccessTools.FieldRefAccess<NPCCounter, LevelConfig>("config");
            private static int _penCount; private static float _penAt;

            private static int PenCount()
            {
                if (Time.unscaledTime < _penAt) return _penCount;
                _penAt = Time.unscaledTime + 0.5f;
                return _penCount = StaySync.StayingHere(SceneManager.GetActiveScene().name, Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneKey : "");
            }

            /// <summary>The number on the pen: everyone's animals in it (it is one pen for all).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCCounter), "Update")]
            private static void AfterPenNumber(NPCCounter __instance)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || __instance.NumberText == null) return;
                    var cfg = CounterConfig(__instance);
                    if (cfg == null || !cfg.IsFarm) return;
                    // the room the game checks (an upgraded pen brings its own, bigger one), not the first one found
                    var now = Santhai.SceneConfig;
                    int room = now != null && now.IsFarm ? now.MinionDropLimited : cfg.MinionDropLimited;
                    __instance.NumberText.text = PenCount() + "/" + room;
                }
                catch { }
            }

            /// <summary>Leaving one in a full pen (counting everyone's): no room.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(GUINPCFollower), nameof(GUINPCFollower.CanDrop))]
            private static void AfterCanDrop(ref bool __result)
            {
                try
                {
                    if (!__result || !CoopFlow.InSharedWorld || Santhai.SceneConfig == null || Santhai.SceneConfig.MinionDropLimited <= 0) return;
                    if (Object.FindObjectOfType<NPCStayAt>() != null) return; // (the game lets those in anyway)
                    _penAt = 0f;
                    if (PenCount() < Santhai.SceneConfig.MinionDropLimited) return;
                    __result = false;
                    if (Santhai.ToolTipObj != null) Santhai.ToolTipObj.SetText(Santhai.Language == Santhai.GameLanguage.TH ? "ห้องเต็ม" : "Room is full");
                }
                catch { }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PetingObject), nameof(PetingObject.ReceiveFood))]
            private static void BeforeFill(PetingObject __instance, out float __state) => __state = __instance.FoodHas;
            [HarmonyPostfix, HarmonyPatch(typeof(PetingObject), nameof(PetingObject.ReceiveFood))]
            private static void AfterFill(PetingObject __instance, float __state) { if (_inside == 0) Changed(__instance, __instance.FoodHas - __state); }

            [HarmonyPrefix, HarmonyPatch(typeof(PetingObject), nameof(PetingObject.Eat))]
            private static void BeforeEat(PetingObject __instance, out float __state) => __state = __instance.FoodHas;
            [HarmonyPostfix, HarmonyPatch(typeof(PetingObject), nameof(PetingObject.Eat))]
            private static void AfterEat(PetingObject __instance, float __state)
            {
                if (_inside != 0) return;
                // the game lets it go below zero for a moment (clamped next frame): count only what was there
                float after = Mathf.Max(0f, __instance.FoodHas);
                Changed(__instance, after - __state);
            }

            /// <summary>Feed put into the tank of an upgraded pen.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(AutoPetting), nameof(AutoPetting.Active))]
            private static void BeforeTankFill(AutoPetting __instance, out float __state) => __state = __instance.Value;
            [HarmonyPostfix, HarmonyPatch(typeof(AutoPetting), nameof(AutoPetting.Active))]
            private static void AfterTankFill(AutoPetting __instance, float __state)
            {
                if (_inside != 0 || !CoopFlow.InSharedWorld) return;
                float after = __instance.ValueMax > 0f ? Mathf.Min(__instance.Value, __instance.ValueMax) : __instance.Value;
                ChangedKey(TankKeyOf(__instance), after - __state, __instance.ValueMax);
            }

            internal struct TankTurn { public PetingObject Held; public float Food, Tank; public bool Ran; }

            /// <summary>
            /// The tank fills the trough by itself (straight into its level, not as a feed): only on the machine that runs
            /// this map, and that change goes to everyone (elsewhere it would happen once per screen, or be undone).
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(AutoPetting), "Update")]
            private static void BeforeTank(AutoPetting __instance, out TankTurn __state)
            {
                __state = default;
                if (!CoopFlow.InSharedWorld || __instance.Petting == null) return;
                if (MonsterSync.PuppetMode) { __state.Held = __instance.Petting; __instance.Petting = null; return; }
                if (__instance.ValueMax > 0f) __instance.Value = Mathf.Clamp(__instance.Value, 0f, __instance.ValueMax);
                __state.Ran = true; __state.Food = __instance.Petting.FoodHas; __state.Tank = __instance.Value;
            }
            [HarmonyFinalizer, HarmonyPatch(typeof(AutoPetting), "Update")]
            private static void AfterTank(AutoPetting __instance, TankTurn __state)
            {
                try
                {
                    if (__state.Held != null) { __instance.Petting = __state.Held; return; }
                    if (!__state.Ran || _inside != 0 || __instance.Petting == null) return;
                    float food = __instance.Petting.FoodHas - __state.Food, tank = __instance.Value - __state.Tank;
                    if (Mathf.Abs(food) > 0.0001f) Changed(__instance.Petting, food);
                    if (Mathf.Abs(tank) > 0.0001f) ChangedKey(TankKeyOf(__instance), tank, __instance.ValueMax);
                }
                catch { }
            }
        }
    }
}
