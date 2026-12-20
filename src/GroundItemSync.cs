using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Shared items on the ground (only while in the host's world):
    /// - whoever drops an item (monster loot, a dropped stack, harvest) tells everyone; a copy appears for whoever is
    ///   in that map. Whoever picks one up tells everyone, and it disappears for the others. Matched by ItemUID.
    /// - The host keeps a list of what lies in every map (worlds\&lt;world&gt;\ground-items.txt), so someone who walks
    ///   into a map later still finds the items there, also after a save.
    /// - Walking over an item picks it up (the game only does that on a fresh touch and never for dropped stacks);
    ///   your own dropped stack only once you've stepped away from it.
    /// - A friend's game neither loads its own ground items into the host's world nor saves the host's into its save.
    /// </summary>
    internal static class GroundItemSync
    {
        private const char Sep = (char)31;

        /// <summary>True while we create a copy of someone else's item (so it isn't announced again).</summary>
        private static bool _applying;

        private class Rec
        {
            public string Key, Addition, Upgraded, Gem;
            public int Num;
            public float X, Y, Life, Extra;
            public float Left; // seconds of life left; only counts down while someone is in that map
            public long Born;  // host's game time when it was dropped (it goes after 3 game days)
        }

        private const float DaysOnGround = 3f;
        private static long Now => Santhai.timer != null ? Santhai.timer.GameTime : 0;

        private static readonly Dictionary<string, Dictionary<string, Rec>> _maps = new Dictionary<string, Dictionary<string, Rec>>(); // host
        private static readonly List<ItemDrop> _toAnnounce = new List<ItemDrop>();
        /// <summary>Items we dropped that are still flying / rolling: our physics is the real one, the others follow it.</summary>
        private static readonly List<(ItemDrop d, float since)> _settling = new List<(ItemDrop, float)>();
        private static float _nextStream;
        /// <summary>Copies of someone else's item in flight: where its owner's physics has it now.</summary>
        private static readonly Dictionary<string, (Vector3 pos, float rot, bool rest)> _flight = new Dictionary<string, (Vector3, float, bool)>();

        // ------------------------------------------------------------------ every item here, without looking for them
        //
        // Looking through the whole map for items (FindObjectsOfType) every time one arrived, and 7x a second for
        // walking over them, cost little with a few items and froze the game with thousands (2000 arriving = 2000
        // look-ups over 2000 items). The game creating an item puts it on this list now; a destroyed one drops off.

        private static readonly List<ItemDrop> _live = new List<ItemDrop>();
        private static int _liveFrame = -1, _liveScene = -1;

        /// <summary>The items in this map (no destroyed ones). Don't hold on to it across frames.</summary>
        internal static List<ItemDrop> Live
        {
            get
            {
                if (_liveFrame == Time.frameCount) return _live;
                _liveFrame = Time.frameCount;
                int scene = SceneManager.GetActiveScene().handle;
                if (scene != _liveScene)
                {
                    // a new map: start from what is really there (once)
                    _liveScene = scene;
                    _live.Clear(); _byUid.Clear();
                    _live.AddRange(Object.FindObjectsOfType<ItemDrop>());
                    return _live;
                }
                int w = 0;
                for (int i = 0; i < _live.Count; i++) { var d = _live[i]; if (d != null) _live[w++] = d; }
                if (w < _live.Count) _live.RemoveRange(w, _live.Count - w);
                return _live;
            }
        }

        internal static int LiveCount => Live.Count;

        private static readonly Dictionary<string, ItemDrop> _byUid = new Dictionary<string, ItemDrop>();
        private static int _indexFrame = -1;

        private static void Index(ItemDrop d)
        {
            if (d != null && !string.IsNullOrEmpty(d.ItemUID)) _byUid[d.ItemUID] = d;
        }

        private static void Reindex()
        {
            _indexFrame = Time.frameCount;
            _byUid.Clear();
            var live = Live;
            for (int i = 0; i < live.Count; i++) Index(live[i]);
        }

        // Copies of other people's items waiting to be made: a few milliseconds' worth a frame (making 2000 items in
        // one frame stopped the game for seconds when walking into a map full of them).
        private static readonly Queue<string> _pendingOrder = new Queue<string>();
        private static readonly Dictionary<string, (Rec rec, float life)> _pending = new Dictionary<string, (Rec, float)>();
        private static int _pendingScene = -1;

        private static void QueueSpawn(string uid, Rec rec, float life = -1f)
        {
            if (string.IsNullOrEmpty(uid)) return;
            int scene = SceneManager.GetActiveScene().handle;
            if (scene != _pendingScene) { _pendingScene = scene; _pending.Clear(); _pendingOrder.Clear(); }
            if (!_pending.ContainsKey(uid)) _pendingOrder.Enqueue(uid);
            _pending[uid] = (rec, life);
        }

        private static void SpawnPending()
        {
            if (_pendingOrder.Count == 0) return;
            if (SceneManager.GetActiveScene().handle != _pendingScene) { _pending.Clear(); _pendingOrder.Clear(); return; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), budget = System.Diagnostics.Stopwatch.Frequency * 3 / 1000;
            int n = 0;
            while (_pendingOrder.Count > 0)
            {
                string uid = _pendingOrder.Dequeue();
                if (!_pending.TryGetValue(uid, out var p)) continue; // picked up meanwhile
                _pending.Remove(uid);
                SpawnCopy(uid, p.rec, p.life);
                if (++n >= 5 && System.Diagnostics.Stopwatch.GetTimestamp() - t0 > budget) break;
            }
        }

        private static CoopSession S => CoopSession.Instance;
        private static bool Active => CoopFlow.InSharedWorld && S != null && S.Peers.Count > 0;
        private static bool IsHost => S != null && S.IsHost;
        private static string SceneName => HomeMaps.Current;

        internal static bool GuestInHostWorld
        {
            get
            {
                var s = S;
                return s != null && s.InLobby && !s.IsHost && CoopFlow.Instance != null &&
                       CoopFlow.Instance.Stage == CoopFlow.ClientStage.InHostWorld;
            }
        }

        // ------------------------------------------------------------------ send

        private static void Write(BinaryWriter w, string scene, string uid, Rec r)
        {
            w.Write(scene); w.Write(uid);
            w.Write(r.Key ?? ""); w.Write(r.Num);
            w.Write(r.X); w.Write(r.Y);
            w.Write(r.Life);
            w.Write(r.Addition ?? ""); w.Write(r.Upgraded ?? ""); w.Write(r.Gem ?? "");
            w.Write(r.Extra);
        }

        private static Rec RecOf(ItemDrop d) => new Rec
        {
            Key = d.Item.ItemKey ?? "", Num = d.Number, X = d.transform.position.x, Y = d.transform.position.y,
            Life = d.LifeTime, Addition = d.AdditionData ?? "", Upgraded = d.UpgradedData ?? "", Gem = d.GemData ?? "", Extra = d.Data,
            Left = d.LifeTime > 0f ? d.LifeTime : 60f,
        };

        private static void Announce(ItemDrop drop)
        {
            if (drop == null || drop.Item == null || !CoopFlow.InSharedWorld || S == null) return;
            if (string.IsNullOrEmpty(drop.ItemUID)) drop.ItemUID = Santhai.GetUniqueID();
            var rec = RecOf(drop);
            if (IsHost) Remember(SceneName, drop.ItemUID, rec);
            if (S.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.ItemSpawn, S.Me.m_SteamID, out var ms);
            Write(w, SceneName, drop.ItemUID, rec);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void AnnouncePickup(ItemDrop drop)
        {
            if (_applying || drop == null || string.IsNullOrEmpty(drop.ItemUID) || !CoopFlow.InSharedWorld || S == null) return;
            _toAnnounce.Remove(drop);
            _settling.RemoveAll(x => x.d == drop);
            if (IsHost) Forget(SceneName, drop.ItemUID);
            if (S.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.ItemTaken, S.Me.m_SteamID, out var ms);
            w.Write(SceneName);
            w.Write(drop.ItemUID);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
        }

        // ------------------------------------------------------------------ receive

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString();
                if ((MsgType)data[0] == MsgType.ItemList)
                {
                    // the host's full list for this map: items only we have here (from an old drop that never got
                    // to the host) aren't anyone else's: they go, everyone sees the same ground
                    var keep = new HashSet<string>(); int n = r.ReadInt32();
                    for (int i = 0; i < n; i++) keep.Add(r.ReadString());
                    if (!CoopFlow.InSharedWorld || scene != SceneName) return;
                    int gone = 0;
                    var flying = new HashSet<ItemDrop>(_toAnnounce);
                    foreach (var x in _settling) flying.Add(x.d);
                    var live = Live;
                    for (int i = 0; i < live.Count; i++)
                    {
                        var d = live[i];
                        if (d == null || string.IsNullOrEmpty(d.ItemUID) || keep.Contains(d.ItemUID) || flying.Contains(d)) continue;
                        d.IsPickAble = false; Object.Destroy(d.gameObject); gone++;
                    }
                    Plugin.Log.LogInfo($"Ground items in {scene}: {n} from the host" + (gone > 0 ? $", {gone} only we had removed." : "."));
                    return;
                }
                string uid = r.ReadString();
                if ((MsgType)data[0] == MsgType.ItemMove || (MsgType)data[0] == MsgType.ItemRest)
                {
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
                    float rot = r.ReadSingle();
                    bool rest = (MsgType)data[0] == MsgType.ItemRest;
                    if (IsHost && _maps.TryGetValue(scene, out var m) && m.TryGetValue(uid, out var rr)) { rr.X = pos.x; rr.Y = pos.y; if (rest) _dirty = true; }
                    if (CoopFlow.InSharedWorld && scene == SceneName)
                    {
                        if (_pending.TryGetValue(uid, out var wait)) { wait.rec.X = pos.x; wait.rec.Y = pos.y; } // not made yet: made where it is now
                        else { _flight[uid] = (pos, rot, rest); _flightAt[uid] = Time.unscaledTime; }
                    }
                    return;
                }
                if ((MsgType)data[0] == MsgType.ItemTaken)
                {
                    if (IsHost) Forget(scene, uid);
                    if (CoopFlow.InSharedWorld && scene == SceneName) RemoveLocal(uid);
                    return;
                }
                var rec = new Rec { Key = r.ReadString(), Num = r.ReadInt32(), X = r.ReadSingle(), Y = r.ReadSingle(), Life = r.ReadSingle() };
                rec.Addition = r.ReadString(); rec.Upgraded = r.ReadString(); rec.Gem = r.ReadString(); rec.Extra = r.ReadSingle();
                rec.Left = rec.Life > 0f ? rec.Life : 60f;
                if (IsHost) Remember(scene, uid, rec);
                if (CoopFlow.InSharedWorld && scene == SceneName && !Santhai.IsLoadingScene) QueueSpawn(uid, rec);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Bad ground-item message: {e.Message}"); }
        }

        private static void SpawnCopy(string uid, Rec rec, float lifeLeft = -1f)
        {
            if (Find(uid) != null || Santhai.itemManager == null) return;
            float life = lifeLeft > 0f ? lifeLeft : (rec.Life > 0f ? rec.Life : 60f);
            var pos = new Vector3(rec.X, rec.Y, 0f);
            _applying = true;
            ItemDrop copy;
            try
            {
                copy = string.IsNullOrEmpty(rec.Upgraded)
                    ? Santhai.itemManager.DropItem(rec.Key, rec.Num, pos, false, false, life, rec.Addition)
                    : Santhai.itemManager.DropItemWithUpgradedData(rec.Key, rec.Num, pos, false, false, life, rec.Addition, rec.Upgraded, rec.Extra, false, false);
            }
            finally { _applying = false; }
            if (copy == null) return;
            _toAnnounce.Remove(copy);
            copy.ItemUID = uid;
            copy.GemData = rec.Gem;
            copy.Droping = false;
            Index(copy);
            Pin(copy, pos);
        }

        /// <summary>Holds a copy exactly where it lies for its owner (no falling through a slope it was dropped over).</summary>
        private static void Pin(ItemDrop d, Vector3 pos)
        {
            d.transform.position = pos;
            var rb = d.RigidBody != null ? d.RigidBody : d.GetComponent<Rigidbody2D>();
            if (rb != null)
            {
                rb.velocity = Vector2.zero; rb.angularVelocity = 0f;
                rb.bodyType = RigidbodyType2D.Kinematic; rb.gravityScale = 0f; rb.freezeRotation = true;
                rb.position = pos;
            }
            if (d.Collidor != null) d.Collidor.isTrigger = true;
        }

        /// <summary>Owner: send where our flying items are (10x a second), and once more, reliably, where they come to rest.</summary>
        private static void StreamFlights()
        {
            if (_settling.Count == 0 || Time.unscaledTime < _nextStream) return;
            _nextStream = Time.unscaledTime + 1f / 60f;
            for (int i = _settling.Count - 1; i >= 0; i--)
            {
                var (d, since) = _settling[i];
                if (d == null) { _settling.RemoveAt(i); continue; }
                float age = Time.unscaledTime - since;
                var rb = d.RigidBody;
                bool still = rb == null || rb.bodyType != RigidbodyType2D.Dynamic || rb.velocity.sqrMagnitude < 0.01f;
                bool rest = (still && age > 0.5f) || age > 5f;
                SendFlight(d, rest);
                if (rest) _settling.RemoveAt(i);
            }
        }

        private static void SendFlight(ItemDrop d, bool rest)
        {
            if (!CoopFlow.InSharedWorld || S == null || string.IsNullOrEmpty(d.ItemUID)) return;
            var p = d.transform.position;
            if (IsHost && _maps.TryGetValue(SceneName, out var m) && m.TryGetValue(d.ItemUID, out var rec)) { rec.X = p.x; rec.Y = p.y; }
            if (S.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(rest ? MsgType.ItemRest : MsgType.ItemMove, S.Me.m_SteamID, out var ms);
            w.Write(SceneName); w.Write(d.ItemUID);
            w.Write(p.x); w.Write(p.y); w.Write(d.transform.eulerAngles.z);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: rest);
        }

        /// <summary>Copies follow their owner's flight (smoothed), then sit exactly where it landed.</summary>
        private static readonly Dictionary<string, float> _flightAt = new Dictionary<string, float>();

        private static void MoveCopies()
        {
            if (_flight.Count == 0) return;
            float now = Time.unscaledTime;
            float k = 1f - Mathf.Exp(-20f * Time.deltaTime);
            List<string> done = null;
            foreach (var kv in _flight)
            {
                var f = kv.Value;
                var d = Find(kv.Key);
                if (d == null)
                {
                    // not here (picked up, another map): forget it after a while
                    if (!_flightAt.TryGetValue(kv.Key, out float heard) || now - heard > 3f) (done ??= new List<string>()).Add(kv.Key);
                    continue;
                }
                var at = d.transform.position;
                var to = new Vector3(f.pos.x, f.pos.y, at.z);
                var p = f.rest || Vector2.Distance(at, to) > 4f ? to : Vector3.Lerp(at, to, k);
                var rot = Quaternion.Euler(0f, 0f, f.rot);
                d.transform.SetPositionAndRotation(p, f.rest ? rot : Quaternion.Slerp(d.transform.rotation, rot, k));
                var rb = d.RigidBody;
                if (rb != null) { rb.position = p; rb.velocity = Vector2.zero; }
                if (f.rest) (done ??= new List<string>()).Add(d.ItemUID);
            }
            if (done != null) foreach (var u in done) { _flight.Remove(u); _flightAt.Remove(u); }
            if (_flight.Count > 200) { _flight.Clear(); _flightAt.Clear(); }
        }

        /// <summary>The item with this id here (looked up by id; the list is rebuilt at most once a frame).</summary>
        private static ItemDrop Find(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            if (_byUid.TryGetValue(uid, out var d) && d != null && d.ItemUID == uid) return d;
            if (_indexFrame == Time.frameCount) return null;
            Reindex();
            return _byUid.TryGetValue(uid, out d) && d != null && d.ItemUID == uid ? d : null;
        }

        private static void RemoveLocal(string uid)
        {
            _pending.Remove(uid);
            var d = Find(uid);
            if (d == null) return;
            d.IsPickAble = false;
            Object.Destroy(d.gameObject);
        }

        /// <summary>Debug: every item lying in this map goes, for everyone (as if picked up).</summary>
        internal static string DebugClear()
        {
            var live = new List<ItemDrop>(Live);
            int n = 0;
            foreach (var d in live)
            {
                if (d == null) continue;
                AnnouncePickup(d);
                d.IsPickAble = false;
                Object.Destroy(d.gameObject);
                n++;
            }
            _pending.Clear(); _pendingOrder.Clear();
            return Lang.T($"ลบของบนพื้น {n} ชิ้นในแมพนี้ (คนอื่นในแมพนี้หายด้วย)", $"Removed {n} ground items in this map (gone for everyone here too)");
        }

        /// <summary>Host: a friend walked into a map; send what lies there.</summary>
        internal static void OnAsk(Steamworks.CSteamID from, byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
                string scene = r.ReadString();
                if (CoopFlow.InSharedWorld && scene == SceneName) RefreshFromLive();
                _maps.TryGetValue(scene, out var map);
                map ??= new Dictionary<string, Rec>();
                Prune(map);
                foreach (var kv in map)
                {
                    using var w = Protocol.BeginOwned(MsgType.ItemSpawn, S.Me.m_SteamID, out var ms);
                    var rec = kv.Value;
                    float left = Mathf.Max(10f, rec.Left);
                    Write(w, scene, kv.Key, new Rec
                    {
                        Key = rec.Key, Num = rec.Num, X = rec.X, Y = rec.Y, Life = left,
                        Addition = rec.Addition, Upgraded = rec.Upgraded, Gem = rec.Gem, Extra = rec.Extra,
                    });
                    w.Flush();
                    var bytes = ms.ToArray();
                    SteamTransport.Send(from, bytes, bytes.Length, reliable: true);
                }
                // ...and that this is all there is: whatever else they have lying there is only on their screen
                using (var w = Protocol.BeginOwned(MsgType.ItemList, S.Me.m_SteamID, out var ms))
                {
                    w.Write(scene); w.Write(map.Count);
                    foreach (var k in map.Keys) w.Write(k);
                    w.Flush();
                    var bytes = ms.ToArray();
                    SteamTransport.Send(from, bytes, bytes.Length, reliable: true);
                }
                Plugin.Log.LogInfo($"Ground items in {scene}: {map.Count} sent to {S.NameOf(from)}.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Ground items (ask): {e.Message}"); }
        }

        // ------------------------------------------------------------------ host list

        private static void Remember(string scene, string uid, Rec rec)
        {
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(uid)) return;
            if (!_maps.TryGetValue(scene, out var map)) _maps[scene] = map = new Dictionary<string, Rec>();
            if (map.TryGetValue(uid, out var was) && was.Born > 0) rec.Born = was.Born; // the same item again (moved, re-sent)
            if (rec.Born <= 0) rec.Born = Now;
            map[uid] = rec;
            _dirty = true;
        }

        private static void Forget(string scene, string uid)
        {
            if (_maps.TryGetValue(scene ?? "", out var map) && map.Remove(uid)) _dirty = true;
        }

        private static void Prune(Dictionary<string, Rec> map)
        {
            List<string> old = null;
            foreach (var kv in map) if (kv.Value.Left <= 0f) (old ??= new List<string>()).Add(kv.Key);
            if (old != null) { foreach (var k in old) map.Remove(k); _dirty = true; }
        }

        /// <summary>Host: where items here really lie now (they fall and roll after being dropped).</summary>
        private static void RefreshFromLive()
        {
            if (!_maps.TryGetValue(SceneName, out var map)) return;
            var live = Live;
            for (int i = 0; i < live.Count; i++)
            {
                var d = live[i];
                if (d != null && !string.IsNullOrEmpty(d.ItemUID) && map.TryGetValue(d.ItemUID, out var rec))
                { rec.X = d.transform.position.x; rec.Y = d.transform.position.y; }
            }
        }

        // ------------------------------------------------------------------ tick

        private static int _sceneHandle = -1;
        private static bool _mapDone;
        private static float _nextPick;
        private static readonly Dictionary<ItemDrop, float> _firstSeen = new Dictionary<ItemDrop, float>();
        private static readonly HashSet<ItemDrop> _waitStepAway = new HashSet<ItemDrop>();
        private static readonly Dictionary<ItemDrop, float> _retryAt = new Dictionary<ItemDrop, float>();
        private static float _nextSeenSweep;

        private static float _nextAge;
        private static readonly List<(ulong, float)> _who = new List<(ulong, float)>();

        /// <summary>Host: items only age in maps someone is standing in (like the game, where unloaded maps wait).</summary>
        private static void Age()
        {
            // Items on the ground don't expire in the game (their "life" is only saved with them): nor here. They
            // stay until someone picks them up. (Counting it down lost items after people went in and out of houses.)
            return;
#pragma warning disable CS0162
            if (!IsHost || _maps.Count == 0 || Time.unscaledTime < _nextAge) return;
            float dt = Time.unscaledTime - (_nextAge - 1f);
            _nextAge = Time.unscaledTime + 1f;
            if (dt > 5f) dt = 1f;
            foreach (var m in _maps)
            {
                bool occupied = CoopFlow.InSharedWorld && !Santhai.IsLoadingScene && m.Key == SceneName;
                if (!occupied && PlayerSync.Instance != null) { _who.Clear(); PlayerSync.Instance.OthersInScene(m.Key, _who); occupied = _who.Count > 0; }
                if (!occupied) continue;
                foreach (var r in m.Value.Values) r.Left -= dt;
                Prune(m.Value);
            }
#pragma warning restore CS0162
        }

        private static float _nextExpire;

        /// <summary>Host: items lie on the ground for 3 days of the host's game time, then go for everyone.</summary>
        private static void Expire()
        {
            if (!IsHost || _maps.Count == 0 || Time.unscaledTime < _nextExpire || Santhai.timer == null || Santhai.timer.SecPerDay <= 0f) return;
            _nextExpire = Time.unscaledTime + 5f;
            long now = Now, life = (long)(Santhai.timer.SecPerDay * DaysOnGround);
            if (now <= 0) return;
            int n = 0;
            foreach (var m in _maps)
            {
                List<string> old = null;
                foreach (var kv in m.Value)
                {
                    if (kv.Value.Born <= 0) { kv.Value.Born = now; _dirty = true; continue; } // from before this rule: counts from now
                    if (now - kv.Value.Born >= life) (old ??= new List<string>()).Add(kv.Key);
                }
                if (old == null) continue;
                foreach (var uid in old)
                {
                    m.Value.Remove(uid);
                    _dirty = true; n++;
                    if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene && m.Key == SceneName) RemoveLocal(uid);
                    if (S != null && S.Peers.Count > 0)
                    {
                        using var w = Protocol.BeginOwned(MsgType.ItemTaken, S.Me.m_SteamID, out var ms);
                        w.Write(m.Key); w.Write(uid);
                        w.Flush();
                        S.SendOwned(ms.ToArray(), reliable: true);
                    }
                }
            }
            if (n > 0) Plugin.Log.LogInfo($"Ground items: {n} lay there for {DaysOnGround:0} days and went.");
        }

        internal static void Tick()
        {
            TrackWorld();
            Age();
            Expire();
            if (_toAnnounce.Count > 0)
            {
                // Announced a frame later: the game sets the item's id/flags right after creating it.
                var list = new List<ItemDrop>(_toAnnounce);
                _toAnnounce.Clear();
                // Several pieces dropped at once can share one id (the game copies the stack's id): give each its own.
                var mine = new HashSet<ItemDrop>(list);
                var taken = new Dictionary<string, ItemDrop>();
                var live = Live;
                for (int i = 0; i < live.Count; i++)
                {
                    var d = live[i];
                    if (d != null && !string.IsNullOrEmpty(d.ItemUID) && !mine.Contains(d)) taken[d.ItemUID] = d;
                }
                foreach (var d in list)
                {
                    if (d == null) continue;
                    if (string.IsNullOrEmpty(d.ItemUID) || taken.ContainsKey(d.ItemUID))
                        d.ItemUID = Santhai.GetUniqueID() + "-" + Random.Range(0, 1 << 30).ToString("X");
                    taken[d.ItemUID] = d;
                    Index(d);
                    Announce(d);
                    _settling.Add((d, Time.unscaledTime));
                }
            }
            StreamFlights();
            if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) SpawnPending();
            MoveCopies();
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) { _sceneHandle = -1; return; }

            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _sceneHandle) { _sceneHandle = scene.handle; _mapDone = false; _firstSeen.Clear(); _waitStepAway.Clear(); _retryAt.Clear(); }
            if (!_mapDone && Time.timeSinceLevelLoad > 3f)
            {
                _mapDone = true;
                OnMapReady();
            }
            WalkOverPickup();
        }

        private static void OnMapReady()
        {
            if (IsHost)
            {
                // Items friends left here while we were away (ours from the save are already lying here).
                if (!_maps.TryGetValue(SceneName, out var map)) return;
                Prune(map);
                foreach (var kv in new List<KeyValuePair<string, Rec>>(map))
                    QueueSpawn(kv.Key, kv.Value, Mathf.Max(10f, kv.Value.Left));
                return;
            }
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.ItemAsk);
            w.Write(SceneName);
            w.Flush();
            S.SendToHost(ms.ToArray(), reliable: true);
        }

        private static readonly AccessTools.FieldRef<ItemDrop, bool> Picked = AccessTools.FieldRefAccess<ItemDrop, bool>("picked");

        private static void WalkOverPickup()
        {
            if (Time.unscaledTime < _nextPick) return;
            _nextPick = Time.unscaledTime + 0.15f;
            var pm = Santhai.playerManager;
            var player = pm != null ? pm.Player : null;
            if (player == null || !player.IsAlive || !Santhai.AutoPicking) return;
            if (Santhai.HUD != null && Santhai.HUD.IsDialogOpenned()) return;
            var col = player.GetComponent<Collider2D>();
            Bounds b = col != null ? col.bounds : new Bounds(player.transform.position + Vector3.up * 0.5f, new Vector3(0.6f, 1.2f, 1f));
            b.Expand(new Vector3(0.5f, 0.4f, 100f));
            Bounds far = b; far.Expand(new Vector3(1.5f, 1f, 0f));
            float now = Time.unscaledTime;
            Vector3 me = b.center;
            var live = Live;
            for (int i = 0, count = live.Count; i < count && i < live.Count; i++) // (picking one up can drop another: added at the end)
            {
                var d = live[i];
                if (d == null) continue;
                var at = d.transform.position;
                float dx = at.x - me.x, dy = at.y - me.y;
                if (dx * dx + dy * dy > 49f) continue; // more than 7 away: nothing to do with it yet
                if (d.Item == null || !d.IsPickAble || Picked(d)) continue;
                if (!_firstSeen.TryGetValue(d, out float seen))
                {
                    _firstSeen[d] = seen = now;
                    // Our own dropped stack (or one we were standing on when it appeared): only after stepping away.
                    if (d.Droping && b.Contains(d.transform.position)) _waitStepAway.Add(d);
                }
                var p = at;
                if (_waitStepAway.Contains(d)) { if (!far.Contains(p)) _waitStepAway.Remove(d); continue; }
                if (now - seen < 0.6f || !b.Contains(p)) continue;
                if (_retryAt.TryGetValue(d, out float retry) && now < retry) continue;
                _retryAt[d] = now + 2f; // bag full etc.: don't spam
                d.Select(player.gameObject);
            }
            if (_firstSeen.Count > 200 && now >= _nextSeenSweep)
            {
                _nextSeenSweep = now + 5f;
                var dead = new List<ItemDrop>();
                foreach (var k in _firstSeen.Keys) if (k == null) dead.Add(k);
                foreach (var k in dead) { _firstSeen.Remove(k); _retryAt.Remove(k); _waitStepAway.Remove(k); }
            }
        }

        // ------------------------------------------------------------------ host: keep them with the world

        private static string _world = "";
        private static bool _dirty;
        private static float _nextAutoSave;
        private static string StoreFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "ground-items.txt");

        private static void TrackWorld()
        {
            string world = S != null && S.InLobby && !S.IsHost ? "" : MpWorlds.CurrentWorldUid ?? "";
            if (world == _world)
            {
                if (_dirty && !string.IsNullOrEmpty(_world) && Time.unscaledTime >= _nextAutoSave) { _nextAutoSave = Time.unscaledTime + 60f; Save(); }
                return;
            }
            if (!string.IsNullOrEmpty(_world)) Save();
            _maps.Clear(); _dirty = false;
            _world = world;
            if (string.IsNullOrEmpty(world)) return;
            string file = StoreFile(world);
            if (!File.Exists(file)) return;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                int n = 0;
                foreach (var line in File.ReadAllLines(file))
                {
                    var f = line.Split(Sep);
                    if (f.Length < 12) continue;
                    var rec = new Rec { Key = f[2], Addition = f[7], Upgraded = f[8], Gem = f[9] };
                    int.TryParse(f[3], out rec.Num);
                    float.TryParse(f[4], NumberStyles.Float, ci, out rec.X);
                    float.TryParse(f[5], NumberStyles.Float, ci, out rec.Y);
                    float.TryParse(f[6], NumberStyles.Float, ci, out rec.Life);
                    float.TryParse(f[10], NumberStyles.Float, ci, out rec.Extra);
                    float.TryParse(f[11], NumberStyles.Float, ci, out float left);
                    rec.Left = Mathf.Max(10f, left);
                    if (f.Length > 12) long.TryParse(f[12], out rec.Born); // older files: counts from now
                    if (!_maps.TryGetValue(f[0], out var map)) _maps[f[0]] = map = new Dictionary<string, Rec>();
                    map[f[1]] = rec;
                    n++;
                }
                _dirty = false;
                Plugin.Log.LogInfo($"Loaded {n} ground item(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load ground items: {e.Message}"); }
        }

        /// <summary>Host: write what lies in every map next to the world's other data.</summary>
        internal static void Save()
        {
            if (string.IsNullOrEmpty(_world) || MpWorlds.WorldOf(_world) == null) return;
            try
            {
                if (CoopFlow.InSharedWorld && !Santhai.IsLoadingScene) RefreshFromLive();
                var ci = CultureInfo.InvariantCulture;
                var lines = new List<string>();
                foreach (var m in _maps)
                {
                    Prune(m.Value);
                    foreach (var kv in m.Value)
                    {
                        var r = kv.Value;
                        lines.Add(string.Join(Sep.ToString(), m.Key, kv.Key, r.Key, r.Num.ToString(), r.X.ToString(ci), r.Y.ToString(ci),
                            r.Life.ToString(ci), Clean(r.Addition), Clean(r.Upgraded), Clean(r.Gem), r.Extra.ToString(ci),
                            r.Left.ToString(ci), r.Born.ToString(ci)));
                    }
                }
                Directory.CreateDirectory(MpWorlds.WorldDir(_world));
                string file = StoreFile(_world);
                File.WriteAllLines(file + ".tmp", lines);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                _dirty = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save ground items: {e.Message}"); }
        }

        private static string Clean(string s) => (s ?? "").Replace(Sep, ' ').Replace("\r", "").Replace("\n", "");

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix]
            [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem),
                typeof(ItemData), typeof(int), typeof(Vector3), typeof(bool), typeof(bool), typeof(float), typeof(string),
                typeof(Vector2), typeof(bool), typeof(bool), typeof(string), typeof(string))]
            private static void AfterDrop(ItemDrop __result) => Queue(__result);

            /// <summary>Every item the game makes goes on the list of items here.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ItemDrop), "Awake")]
            private static void Born(ItemDrop __instance)
            {
                if (__instance != null && _liveScene == SceneManager.GetActiveScene().handle) _live.Add(__instance);
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ItemManager), "dropItemByUpgradedData")]
            private static void AfterDropUpgraded(ItemDrop __result) => Queue(__result);

            private static void Queue(ItemDrop d)
            {
                if (_applying || d == null || !CoopFlow.InSharedWorld) return;
                if (!_toAnnounce.Contains(d)) _toAnnounce.Add(d);
            }

            [HarmonyPrefix, HarmonyPatch(typeof(ItemDrop), nameof(ItemDrop.Select))]
            private static void BeforePick(ItemDrop __instance, out bool __state) => __state = Picked(__instance);

            [HarmonyPostfix, HarmonyPatch(typeof(ItemDrop), nameof(ItemDrop.Select))]
            private static void AfterPick(ItemDrop __instance, bool __state)
            {
                if (!__state && Picked(__instance)) Safe(() => AnnouncePickup(__instance));
            }

            /// <summary>A friend's own map save must not leak into the host's world, nor the host's items into its save.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), "SaveItemOnScene")]
            private static bool BeforeSaveItems() => !GuestInHostWorld && !HomeMaps.InOthersHouse;

            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), "loadItemOnScene")]
            private static bool BeforeLoadItems(ref IEnumerator __result)
            {
                if (!GuestInHostWorld && !HomeMaps.InOthersHouse) return true;
                __result = Nothing();
                return false;
            }

            private static IEnumerator Nothing() { yield break; }

            /// <summary>
            /// The game deletes an item it finds inside the ground. Long items (weapons, tools) dropped onto a slope,
            /// or a copy put where its owner's lies, can end up there: put it back on top of the ground instead.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ItemDrop), "underGroundChecker")]
            private static bool BeforeUnderGround(ItemDrop __instance)
            {
                try
                {
                    if (!CoopFlow.InSharedSession || __instance == null) return true;
                    var p = __instance.transform.position;
                    bool inside = false;
                    foreach (var h in Physics2D.RaycastAll(new Vector2(p.x, p.y + 0.1f), Vector2.up, 0f, 256))
                        if (h.collider != null && h.collider.tag != "Blocker") { inside = true; break; }
                    if (!inside) return false;
                    var top = Physics2D.Raycast(new Vector2(p.x, p.y + 8f), Vector2.down, 16f, 256);
                    if (top.collider == null) return true; // nowhere to put it: the game's way
                    var at = new Vector3(p.x, top.point.y + 0.35f, p.z);
                    __instance.transform.position = at;
                    var rb = __instance.RigidBody;
                    if (rb != null) { rb.position = at; rb.velocity = Vector2.zero; rb.angularVelocity = 0f; }
                    Plugin.Log.LogInfo($"Item {(__instance.Item != null ? __instance.Item.ItemKey : "?")} was inside the ground: put back on it.");
                    return false;
                }
                catch { return true; }
            }

            private static void Safe(System.Action a)
            {
                try { a(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Ground-item sync: {e.Message}"); }
            }
        }
    }
}
