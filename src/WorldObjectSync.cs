using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// World objects with HP that aren't characters (trees, rocks, crates, bushes...), only while in the host's world:
    /// - every hit someone lands is replayed on the other machines through the game's own damage code, so everyone
    ///   sees the same hit effect, damage number and sound (it can't kill the object there);
    /// - when it breaks, it breaks everywhere (same break effect), with loot only on the destroyer's machine (that loot
    ///   then shows for everyone through <see cref="GroundItemSync"/>).
    /// Matched by the game's UID when it has one, otherwise by name + position.
    /// Every machine also remembers what was destroyed in EVERY map of the host's world (also maps it isn't in), and
    /// applies that quietly when it enters a map, so a bush cut in front of the house is gone for whoever comes later.
    /// The host sends its whole list to friends when they join. Things that regrow come back on the game's own timer.
    /// </summary>
    internal static class WorldObjectSync
    {
        /// <summary>True while we destroy an object on someone else's word (no announce, no loot, no EXP).</summary>
        internal static bool Applying;
        /// <summary>True while we replay someone else's hit (no announce, can't kill).</summary>
        internal static bool ApplyingHit;

        private static bool Active => CoopFlow.InSharedWorld && CoopSession.Instance != null && CoopSession.Instance.Peers.Count > 0;

        // ------------------------------------------------------------------ records (all maps)

        private struct Rec { public string Uid, Key; public Vector2 Pos; public long GameTime; }
        private static readonly Dictionary<string, List<Rec>> _records = new Dictionary<string, List<Rec>>();
        private static int _recordCount;
        private static int _appliedSceneHandle = -1;

        private static long Now => Santhai.timer != null ? Santhai.timer.GameTime : 0;

        /// <summary>When this object was last cut / broken in this world (null: never).</summary>
        internal static long? CutAt(string scene, string uid, string key, Vector2 pos)
        {
            if (!_records.TryGetValue(scene, out var list)) return null;
            foreach (var r in list)
                if (r.Key == key && ((!string.IsNullOrEmpty(uid) && r.Uid == uid) || Vector2.Distance(r.Pos, pos) < 0.3f)) return r.GameTime;
            return null;
        }

        private static void AddRecord(string scene, string uid, string key, Vector2 pos, long time)
        {
            if (!_records.TryGetValue(scene, out var list)) _records[scene] = list = new List<Rec>();
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r.Key == key && (r.Uid == uid && !string.IsNullOrEmpty(uid) || Vector2.Distance(r.Pos, pos) < 0.3f))
                {
                    if (time > r.GameTime) { r.GameTime = time; list[i] = r; _dirty = true; } // grew back and was cut again
                    return;
                }
            }
            list.Add(new Rec { Uid = uid, Key = key, Pos = pos, GameTime = time });
            _dirty = true;
            if (++_recordCount > 4000) { _records.Clear(); _recordCount = 0; } // runaway safety
        }

        /// <summary>Called every frame: on entering a map, quietly remove what others destroyed there.</summary>
        internal static void Tick()
        {
            try { StreamFalls(); MoveFalls(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Falling remains: {e.Message}"); }
            var s = CoopSession.Instance;
            // Records belong to one multiplayer world: ours (host) or the one we joined.
            string world = s != null && s.InLobby && !s.IsHost ? MpWorlds.LobbyWorldUid : MpWorlds.CurrentWorldUid;
            if (world != _world)
            {
                if (IsHostWorld(_world)) SaveForWorld(_world);
                // "" -> a world keeps what the host already sent us on connect; another world starts clean.
                if (!string.IsNullOrEmpty(_world) || IsHostWorld(world)) { _records.Clear(); _recordCount = 0; }
                _dirty = false;
                _world = world;
                _appliedSceneHandle = -1;
                if (IsHostWorld(world))
                {
                    LoadForWorld(world);
                    // Friends who connected before we opened the world got an empty list then: now the real one.
                    var hs = CoopSession.Instance;
                    if (hs != null && hs.IsHost && _recordCount > 0)
                        foreach (var peer in hs.Peers.Values)
                            if (peer.HelloReceived) SendRecords(peer.Id);
                }
            }
            if (s == null || !s.InLobby) return;
            if (_dirty && IsHostWorld(_world) && Time.unscaledTime >= _nextAutoSave) { _nextAutoSave = Time.unscaledTime + 60f; SaveForWorld(_world); }
            if (!CoopFlow.InSharedWorld || Time.timeSinceLevelLoad < 1.5f) return;
            var scene = SceneManager.GetActiveScene();
            if (scene.handle == _appliedSceneHandle) return;
            _appliedSceneHandle = scene.handle;
            if (!_records.TryGetValue(HomeMaps.Current, out var list) || list.Count == 0) return;
            int n = 0;
            foreach (var r in list)
            {
                var target = Find(r.Uid, r.Key, r.Pos);
                if (target == null) continue;
                // Regrowing things whose time is up stay as they are.
                if (target is ResourceObject ro && Now >= r.GameTime + (long)ro.ReGrowTime) continue;
                if (target is ObjectSeal os && os.RebornTime > 0f && !os.PermanentDestory && Now >= r.GameTime + (long)os.RebornTime) continue;
                SilentDestroy(target, r.GameTime);
                n++;
            }
            if (n > 0) Plugin.Log.LogInfo($"Removed {n} object(s) other players destroyed in {HomeMaps.Current}.");
        }

        // ------------------------------------------------------------------ host: keep them with the world

        private static string _world = "";
        private static bool _dirty;
        private static float _nextAutoSave;

        private static bool IsHostWorld(string uid) => !string.IsNullOrEmpty(uid) && MpWorlds.WorldOf(uid) != null;
        private static string RecordsFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "destroyed-objects.txt");

        /// <summary>Host: write every map's destroyed objects (ours and friends') next to the world's other data.</summary>
        internal static void SaveForWorld(string world)
        {
            if (!IsHostWorld(world)) return;
            try
            {
                Directory.CreateDirectory(MpWorlds.WorldDir(world));
                var lines = new List<string> { "# scene	uid	name	x	y	gameTime  (objects destroyed in this multiplayer world)" };
                foreach (var kv in _records)
                    foreach (var r in kv.Value)
                        lines.Add(string.Join("	", kv.Key, r.Uid ?? "", r.Key ?? "",
                            r.Pos.x.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            r.Pos.y.ToString(System.Globalization.CultureInfo.InvariantCulture), r.GameTime.ToString()));
                string file = RecordsFile(world);
                File.WriteAllLines(file + ".tmp", lines);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                _dirty = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save destroyed objects: {e.Message}"); }
        }

        private static void LoadForWorld(string world)
        {
            string file = RecordsFile(world);
            if (!File.Exists(file)) return;
            try
            {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                foreach (var line in File.ReadAllLines(file))
                {
                    if (line.StartsWith("#")) continue;
                    var f = line.Split('	');
                    if (f.Length < 6) continue;
                    if (!float.TryParse(f[3], System.Globalization.NumberStyles.Float, ci, out float x) ||
                        !float.TryParse(f[4], System.Globalization.NumberStyles.Float, ci, out float y) ||
                        !long.TryParse(f[5], out long t)) continue;
                    AddRecord(f[0], f[1], f[2], new Vector2(x, y), t);
                }
                _dirty = false;
                Plugin.Log.LogInfo($"Loaded {_recordCount} destroyed object(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load destroyed objects: {e.Message}"); }
        }

        /// <summary>Host: the game saved (or is closing) - keep the list with the world.</summary>
        internal static void OnHostSaved() { if (IsHostWorld(_world)) SaveForWorld(_world); }

        private static readonly AccessTools.FieldRef<ResourceObject, long> RegrowStart = AccessTools.FieldRefAccess<ResourceObject, long>("timeTmp");

        /// <summary>Destroyed while we weren't here: remove it without effect, sound or loot.</summary>
        private static void SilentDestroy(DamageManager target, long when)
        {
            var deadReplace = target.DeadReplace;
            var deadSound = target.DeadSound;
            var crate = target as BreakableObject;
            var crateFx = crate != null ? crate.DeadObject : null;
            Applying = true;
            try
            {
                target.DeadReplace = null;
                target.DeadSound = new AudioClip[0];
                if (crate != null) crate.DeadObject = null;
                target.LastHit = null;
                target.HealthPoint = 0f;
                target.OnHPChange();
                if (target != null && target.IsAlive) target.Dead(copytransfrom: true);
                if (target is ResourceObject ro) RegrowStart(ro) = when;
                if (target is ObjectSeal seal) // grass / rocks grow back counting from when they were cut, not from now
                {
                    var tr = Traverse.Create(seal);
                    tr.Field<long>("timeTmp").Value = when;
                    tr.Field<float>("timeTempget").Value = when + seal.RebornTime;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Object sync (load): {e.Message}"); }
            finally
            {
                Applying = false;
                if (target != null)
                {
                    target.DeadReplace = deadReplace;
                    target.DeadSound = deadSound;
                    if (crate != null) crate.DeadObject = crateFx;
                }
            }
        }

        /// <summary>
        /// Grass, rocks and the like keep their state (cut, growing back) in each character's own save. A friend in
        /// the host's world loaded theirs - other grass, invisible rocks that could still be hit. There, they start
        /// as the map has them and the host's list of what was destroyed (and when) decides.
        /// </summary>
        [HarmonyPatch(typeof(ObjectEnvironment), nameof(ObjectEnvironment.LoadData))]
        private static class NoOwnEnvironmentInHostWorld
        {
            private static bool Prefix(ObjectEnvironment __instance)
            {
                if (!CoopFlow.InSharedSession || __instance == null) return true;
                var dm = __instance.GetComponent<DamageManager>();
                if (dm == null)
                    return !(GroundItemSync.GuestInHostWorld || HomeMaps.InOthersHouse); // other things: the host keeps its own
                // Grass, rocks...: everyone (host too) gets the shared list's word, in the game's own format, right
                // as the map loads: "0,<when it was cut>" (the game itself decides whether it has grown back by now),
                // or nothing (standing). No own-save leftovers, no flash of grass before it goes.
                try
                {
                    string scene = HomeMaps.MapIdOf(Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneLoaded : SceneManager.GetActiveScene().name);
                    long? when = CutAt(scene, dm.UID, KeyOf(dm.gameObject), dm.transform.position);
                    string data = when.HasValue ? "0," + when.Value : "";
                    __instance.Data = data;
                    __instance.SendMessageUpwards("ApplyData", data, SendMessageOptions.DontRequireReceiver);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Object state on load: {e.Message}"); }
                return false;
            }
        }

        /// <summary>Host -> a friend who just connected: everything destroyed so far.</summary>
        internal static void SendRecords(Steamworks.CSteamID peer)
        {
            if (_recordCount == 0) return;
            using var ms = new MemoryStream(_recordCount * 64 + 16);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)MsgType.ObjRecords);
            w.Write(_records.Count);
            foreach (var kv in _records)
            {
                w.Write(kv.Key);
                w.Write(kv.Value.Count);
                foreach (var r in kv.Value)
                {
                    w.Write(r.Uid ?? ""); w.Write(r.Key ?? ""); w.Write(r.Pos.x); w.Write(r.Pos.y); w.Write(r.GameTime);
                }
            }
            w.Flush();
            var data = ms.ToArray();
            SteamTransport.Send(peer, data, data.Length, reliable: true);
        }

        internal static void ReceiveRecords(byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
                int scenes = r.ReadInt32();
                for (int i = 0; i < scenes; i++)
                {
                    string scene = r.ReadString();
                    int n = r.ReadInt32();
                    for (int k = 0; k < n; k++)
                        AddRecord(scene, r.ReadString(), r.ReadString(), new Vector2(r.ReadSingle(), r.ReadSingle()), r.ReadInt64());
                }
                _appliedSceneHandle = -1; // re-check the map we're in
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Object records: {e.Message}"); }
        }

        // ------------------------------------------------------------------ live

        private static bool IsWorldObject(DamageManager dm) => dm != null && !(dm is CharacterSystem) && !dm.IsPlayer && !(dm is PlayerProxy);

        private static string KeyOf(GameObject go) => go.name.Replace("(Clone)", "").Trim();

        private static System.IO.BinaryWriter Begin(MsgType type, DamageManager dm, out System.IO.MemoryStream ms)
        {
            var w = Protocol.BeginOwned(type, CoopSession.Instance.Me.m_SteamID, out ms);
            w.Write(HomeMaps.Current);
            w.Write(dm.UID ?? "");
            w.Write(KeyOf(dm.gameObject));
            var p = dm.transform.position;
            w.Write(p.x); w.Write(p.y);
            return w;
        }

        internal static void AnnounceDead(DamageManager dm)
        {
            if (Applying || ApplyingHit || !CoopFlow.InSharedWorld || !IsWorldObject(dm) || !dm.IsAlive) return;
            string scene = HomeMaps.Current;
            AddRecord(scene, dm.UID ?? "", KeyOf(dm.gameObject), dm.transform.position, Now);
            if (!Active) return;
            using var w = Begin(MsgType.ObjDestroyed, dm, out var ms);
            w.Write(Now);
            w.Flush();
            CoopSession.Instance.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void AnnounceHit(DamageManager dm, float amount, DamagesType type, bool shown = true)
        {
            if (Applying || ApplyingHit || !Active || !IsWorldObject(dm) || amount <= 0f) return;
            using var w = Begin(MsgType.ObjHit, dm, out var ms);
            w.Write(amount);
            w.Write((int)type);
            w.Write(shown);
            w.Flush();
            CoopSession.Instance.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            if (!CoopFlow.InSharedWorld) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString();
                string uid = r.ReadString(), key = r.ReadString();
                var pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                if ((MsgType)data[0] == MsgType.ObjDestroyed)
                    AddRecord(scene, uid, key, pos, r.ReadInt64()); // remembered even if we're in another map
                if (scene != HomeMaps.Current) return;
                var target = Find(uid, key, pos);
                if (target == null) return;

                if ((MsgType)data[0] == MsgType.ObjHit) { float a = r.ReadSingle(); var ty = (DamagesType)r.ReadInt32(); bool sh = r.BaseStream.Position < r.BaseStream.Length ? r.ReadBoolean() : true; ReplayHit(target, a, ty, sh); }
                else Destroy(target, FallId(uid, key, pos));
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Object sync: {e.Message}"); }
        }

        private static DamageManager Find(string uid, string key, Vector2 pos)
        {
            DamageManager best = null;
            float bestDist = 1.0f;
            foreach (var dm in Object.FindObjectsOfType<DamageManager>())
            {
                if (!IsWorldObject(dm) || !dm.IsAlive) continue;
                if (!string.IsNullOrEmpty(uid) && dm.UID == uid) return dm;
                if (KeyOf(dm.gameObject) != key) continue;
                float d = Vector2.Distance(dm.transform.position, pos);
                if (d < bestDist) { bestDist = d; best = dm; }
            }
            return best;
        }

        /// <summary>Someone else's hit, through the game's damage code: effect, number, sound, shake.</summary>
        private static void ReplayHit(DamageManager target, float amount, DamagesType type, bool shown = true)
        {
            var pkg = new DamagePackage
            {
                Damage = amount,
                MinimumDamage = amount,
                PureDamage = true,
                Type = type,
                ActionAfterHit = shown, // a number / shake only where the hitter's game showed one
                Team = -1,
            };
            ApplyingHit = true;
            try { target.ApplyDamage(pkg); }
            finally { ApplyingHit = false; }
        }

        /// <summary>It broke on someone else's machine: break it here the same way (effect, no loot, no EXP).</summary>
        private static void Destroy(DamageManager target, string fallId = null)
        {
            var before = Remains(target);
            var at = target.transform.position;
            Applying = true;
            try
            {
                target.LastHit = null;
                target.HealthPoint = 0f;
                target.OnHPChange();
                if (target != null && target.IsAlive) target.Dead(copytransfrom: true);
            }
            finally { Applying = false; }
            // What it leaves (a falling trunk...): moves the way it does for the one who broke it, not by our physics.
            if (fallId == null || before == null) return;
            var t = NewRemains(target, before, at);
            if (t == null) { Plugin.Log.LogInfo($"Falling remains: none found here for {fallId}"); return; }
            // Our physics keeps it until the breaker's positions come (then every piece follows them): never stuck in the air.
            AddFallCopy(fallId, t);
        }

        // ------------------------------------------------------------------ falling remains

        private static string FallId(string uid, string key, Vector2 pos) =>
            (uid ?? "") + "|" + key + "|" + Mathf.RoundToInt(pos.x * 10f) + "," + Mathf.RoundToInt(pos.y * 10f);

        /// <summary>The remains objects of this kind that already exist (to tell the new one apart).</summary>
        private static HashSet<int> Remains(DamageManager dm)
        {
            if (dm == null || dm.DeadReplace == null) return null;
            string n = dm.DeadReplace.name;
            var set = new HashSet<int>();
            foreach (var t in Object.FindObjectsOfType<Transform>())
                if (t.parent == null && t.name.StartsWith(n)) set.Add(t.GetInstanceID());
            return set;
        }

        private static Transform NewRemains(DamageManager dm, HashSet<int> before, Vector3 near)
        {
            if (dm == null || dm.DeadReplace == null) return null;
            string n = dm.DeadReplace.name;
            Transform best = null; float bestD = 8f;
            foreach (var t in Object.FindObjectsOfType<Transform>())
            {
                if (t.parent != null || !t.name.StartsWith(n) || before.Contains(t.GetInstanceID())) continue;
                float d = Vector2.Distance(t.position, near);
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        private static readonly List<(Transform t, string id, string scene, float until)> _falls = new List<(Transform, string, string, float)>();

        /// <summary>Someone else's remains here: each moving piece and where the breaker's copy of it is.</summary>
        private class FallCopy
        {
            public Transform Root;
            public Transform[] Parts;
            public Vector3[] Pos;
            public float[] Rot;
            public float Until;
            public bool Follow;
        }

        private static readonly Dictionary<string, FallCopy> _fallCopies = new Dictionary<string, FallCopy>();
        private static float _nextFall;
        internal static int Breaking;
        private static readonly HashSet<string> _unknownFalls = new HashSet<string>();

        /// <summary>The pieces that move (the root, then every body in it: trunk, leaves...), same order on every machine.</summary>
        private static Transform[] PartsOf(Transform root)
        {
            var list = new List<Transform> { root };
            foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true))
                if (rb.transform != root && list.Count < 24) list.Add(rb.transform);
            return list.ToArray();
        }

        /// <summary>Remains of this one that exist before it dies (to find the new one after).</summary>
        internal static HashSet<int> RemainsBefore(DamageManager dm) => Remains(dm);

        /// <summary>It died here: its new remains, streamed as they fall so everyone's copy follows them.</summary>
        internal static Transform LeadRemains(DamageManager dm, HashSet<int> before, Vector3 at, string id)
        {
            if (before == null) return null;
            var t = NewRemains(dm, before, at);
            if (t != null) _falls.Add((t, id, HomeMaps.Current, Time.unscaledTime + 8f));
            return t;
        }

        /// <summary>Remains we made for someone else's death here: they follow that player's as they fall.</summary>
        internal static void FollowRemains(string id, Transform t) { if (t != null && !string.IsNullOrEmpty(id)) AddFallCopy(id, t); }

        private static void AddFallCopy(string id, Transform t)
        {
            var parts = PartsOf(t);
            var c = new FallCopy { Root = t, Parts = parts, Pos = new Vector3[parts.Length], Rot = new float[parts.Length], Until = Time.unscaledTime + 12f };
            for (int i = 0; i < parts.Length; i++) { c.Pos[i] = parts[i].position; c.Rot[i] = parts[i].eulerAngles.z; }
            _fallCopies[id] = c;
        }

        private static void Freeze(Transform t)
        {
            foreach (var rb in t.GetComponentsInChildren<Rigidbody2D>(true)) { rb.velocity = Vector2.zero; rb.angularVelocity = 0f; rb.bodyType = RigidbodyType2D.Kinematic; }
        }

        /// <summary>We broke it: where each piece of its remains is now, 10x a second, for a few seconds.</summary>
        private static void StreamFalls()
        {
            if (_falls.Count == 0 || Time.unscaledTime < _nextFall) return;
            _nextFall = Time.unscaledTime + 1f / 60f;
            var s = CoopSession.Instance;
            for (int i = _falls.Count - 1; i >= 0; i--)
            {
                var f = _falls[i];
                if (f.t == null || Time.unscaledTime > f.until || f.scene != HomeMaps.Current) { _falls.RemoveAt(i); continue; }
                if (s == null || s.Peers.Count == 0) continue;
                var parts = PartsOf(f.t);
                using var w = Protocol.BeginOwned(MsgType.ObjFall, s.Me.m_SteamID, out var ms);
                w.Write(f.scene); w.Write(f.id);
                w.Write((byte)parts.Length);
                foreach (var p in parts)
                {
                    bool on = p != null && p.gameObject.activeInHierarchy;
                    w.Write(on);
                    var pos = p != null ? p.position : Vector3.zero;
                    w.Write(pos.x); w.Write(pos.y); w.Write(p != null ? p.eulerAngles.z : 0f);
                    var sc = p != null ? p.localScale : Vector3.one; // its size (a corpse takes its monster's size there)
                    w.Write(sc.x); w.Write(sc.y);
                }
                w.Flush();
                s.SendOwned(ms.ToArray(), reliable: false);
            }
        }

        internal static void ReceiveFall(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString(), id = r.ReadString();
                int n = r.ReadByte();
                if (scene != HomeMaps.Current) return;
                if (!_fallCopies.TryGetValue(id, out var c) || c.Root == null)
                {
                    if (_unknownFalls.Add(id)) Plugin.Log.LogInfo($"Falling remains: positions for {id}, but no remains of it here.");
                    return;
                }
                if (!c.Follow)
                {
                    Freeze(c.Root);
                    c.Follow = true;
                    Plugin.Log.LogInfo($"Falling remains: following {id} ({n} piece(s) from the breaker, {c.Parts.Length} here) as it falls for the one who broke it.");
                }
                for (int i = 0; i < n; i++)
                {
                    bool on = r.ReadBoolean();
                    float x = r.ReadSingle(), y = r.ReadSingle(), rz = r.ReadSingle();
                    float sx = r.ReadSingle(), sy = r.ReadSingle();
                    if (i >= c.Parts.Length || c.Parts[i] == null) continue;
                    if (Mathf.Abs(sx) > 1e-4f && Mathf.Abs(sy) > 1e-4f) { var cur = c.Parts[i].localScale; c.Parts[i].localScale = new Vector3(sx, sy, cur.z); }
                    if (!on) { if (c.Parts[i].gameObject.activeSelf && i > 0) c.Parts[i].gameObject.SetActive(false); continue; }
                    c.Pos[i] = new Vector3(x, y, c.Parts[i].position.z);
                    c.Rot[i] = rz;
                }
                c.Until = Time.unscaledTime + 12f;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Falling remains: {e.Message}"); }
        }

        private static void MoveFalls()
        {
            if (_fallCopies.Count == 0) return;
            float k = 1f - Mathf.Exp(-15f * Time.deltaTime);
            List<string> done = null;
            foreach (var kv in _fallCopies)
            {
                var c = kv.Value;
                if (c.Root == null || Time.unscaledTime > c.Until) { (done ??= new List<string>()).Add(kv.Key); continue; }
                if (!c.Follow) continue;
                // root first: the pieces under it move with it, then go to their own spots
                for (int i = 0; i < c.Parts.Length; i++)
                {
                    var t = c.Parts[i];
                    if (t == null) continue;
                    t.position = Vector3.Lerp(t.position, c.Pos[i], k);
                    t.rotation = Quaternion.Slerp(t.rotation, Quaternion.Euler(0f, 0f, c.Rot[i]), k);
                }
            }
            if (done != null) foreach (var d in done) _fallCopies.Remove(d);
        }

        /// <summary>
        /// A shared monster's remains (the corpse thrown by the blow): where the map's controller's lands, everyone's
        /// lands - the controller streams its pieces, the others' copies follow them (like a felled tree).
        /// </summary>
        [HarmonyPatch]
        private static class MonsterRemainsPatches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void Before(DamageManager __instance, out (HashSet<int> before, string id, Vector3 at, bool lead) __state)
            {
                __state = default;
                try
                {
                    if (!CoopFlow.InSharedWorld || !(__instance is NPCCharacter npc) || !npc.IsAlive) return;
                    var pup = npc.GetComponent<MonsterPuppet>();
                    int netId = pup != null ? pup.NetId : (MonsterSync.Instance != null ? MonsterSync.Instance.DeathNetId(npc) : 0);
                    if (netId == 0)
                    {
                        // a one-of-a-kind target every machine has (the elephant egg): the one who broke it leads
                        string bid = BossGate.RemainsId(npc);
                        if (bid != null) __state = (Remains(npc), bid, npc.transform.position, !BossGate.BreakingForOthers);
                        return;
                    }
                    __state = (Remains(npc), "mon|" + HomeMaps.Current + "|" + netId, npc.transform.position, pup == null);
                }
                catch { }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void After(DamageManager __instance, (HashSet<int> before, string id, Vector3 at, bool lead) __state)
            {
                if (__state.before == null || __instance == null) return;
                try
                {
                    var t = NewRemains(__instance, __state.before, __state.at);
                    if (t == null) { Plugin.Log.LogInfo($"Monster remains: none found for {__state.id}"); return; }
                    if (__state.lead) { _falls.Add((t, __state.id, HomeMaps.Current, Time.unscaledTime + 8f)); Plugin.Log.LogInfo($"Monster remains: {t.name} ({__state.id}) sent as it falls."); }
                    else AddFallCopy(__state.id, t);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Monster remains: {e.Message}"); }
            }
        }

        [HarmonyPatch]
        private static class BreakingPatches
        {
            /// <summary>Set while a world object breaks here (ours or replayed): what it makes is not sent as effects.</summary>
            [HarmonyPrefix, HarmonyPriority(Priority.First), HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void BreakStart(DamageManager __instance, out bool __state)
            {
                __state = false;
                try { if (IsWorldObject(__instance)) { Breaking++; __state = true; } } catch { }
            }

            [HarmonyFinalizer, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void BreakEnd(bool __state) { if (__state && Breaking > 0) Breaking--; }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void BeforeDead(DamageManager __instance, out (HashSet<int> before, string id, Vector3 at) __state)
            {
                __state = default;
                try
                {
                    // Ours breaking (not someone else's being replayed): watch for the remains it leaves.
                    // Its id as the others get it (the same message's uid, key and spot), taken before it breaks.
                    if (!Applying && !ApplyingHit && CoopFlow.InSharedWorld && IsWorldObject(__instance) && __instance.IsAlive)
                    {
                        var p = __instance.transform.position;
                        __state = (Remains(__instance), FallId(__instance.UID, KeyOf(__instance.gameObject), p), p);
                    }
                    AnnounceDead(__instance);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Object sync: {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void AfterDead(DamageManager __instance, (HashSet<int> before, string id, Vector3 at) __state)
            {
                if (__state.before == null || __instance == null) return;
                try
                {
                    var t = NewRemains(__instance, __state.before, __state.at);
                    if (t != null) { _falls.Add((t, __state.id, HomeMaps.Current, Time.unscaledTime + 8f)); Plugin.Log.LogInfo($"Falling remains: {t.name} ({__state.id}) sent to the others as it falls."); }
                    else Plugin.Log.LogInfo($"Falling remains: none found for {__state.id}");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Falling remains: {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
            private static void BeforeDamage(DamageManager __instance, out float __state) => __state = __instance.HealthPoint;

            /// <summary>Our own hit on a world object: everyone else replays it.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
            private static void AfterDamage(DamageManager __instance, DamagePackage dm, float __state)
            {
                try
                {
                    if (dm == null || !IsWorldObject(__instance)) return;
                    float lost = __state - __instance.HealthPoint;
                    if (lost > 0f) AnnounceHit(__instance, lost, dm.Type, dm.ActionAfterHit);
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Object sync: {e.Message}"); }
            }

            /// <summary>A replayed hit never breaks the object here: the destroyer's machine says when.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.OnHPChange))]
            private static void BeforeHpChange(DamageManager __instance)
            {
                if (ApplyingHit && __instance.HealthPoint <= 0f && IsWorldObject(__instance)) __instance.HealthPoint = 0.01f;
            }

            /// <summary>The crate's shake uses the attacker's position; replayed hits have none.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(BreakableObject), nameof(BreakableObject.OnHit))]
            private static bool BeforeCrateHit(DamagePackage dm) => dm == null || dm.Attacker != null;

            // No loot from objects broken on someone else's word.
            [HarmonyPrefix]
            [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem),
                typeof(ItemData), typeof(int), typeof(Vector3), typeof(bool), typeof(bool), typeof(float), typeof(string),
                typeof(Vector2), typeof(bool), typeof(bool), typeof(string), typeof(string))]
            private static bool BeforeDrop() => !Applying && !ApplyingHit;

            [HarmonyPrefix, HarmonyPatch(typeof(ItemManager), "dropItemByUpgradedData")]
            private static bool BeforeDropUpgraded() => !Applying && !ApplyingHit;

            /// <summary>Multiplayer: menus (bag, map, dialogs) don't stop the world; input stays blocked as usual.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(PlayerInputController), "LateUpdate")]
            private static void KeepWorldRunning()
            {
                if (CoopFlow.InSharedWorld && Santhai.TimeScale < 1f) Santhai.TimeScale = 1f;
            }
        }
    }
}
