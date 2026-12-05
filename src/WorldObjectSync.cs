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
                if (IsHostWorld(world)) LoadForWorld(world);
            }
            if (s == null || !s.InLobby) return;
            if (_dirty && IsHostWorld(_world) && Time.unscaledTime >= _nextAutoSave) { _nextAutoSave = Time.unscaledTime + 60f; SaveForWorld(_world); }
            if (!CoopFlow.InSharedWorld || Time.timeSinceLevelLoad < 1.5f) return;
            var scene = SceneManager.GetActiveScene();
            if (scene.handle == _appliedSceneHandle) return;
            _appliedSceneHandle = scene.handle;
            if (!_records.TryGetValue(scene.name, out var list) || list.Count == 0) return;
            int n = 0;
            foreach (var r in list)
            {
                var target = Find(r.Uid, r.Key, r.Pos);
                if (target == null) continue;
                // Regrowing things whose time is up stay as they are.
                if (target is ResourceObject ro && Now >= r.GameTime + (long)ro.ReGrowTime) continue;
                SilentDestroy(target, r.GameTime);
                n++;
            }
            if (n > 0) Plugin.Log.LogInfo($"Removed {n} object(s) other players destroyed in {scene.name}.");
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
            w.Write(SceneManager.GetActiveScene().name);
            w.Write(dm.UID ?? "");
            w.Write(KeyOf(dm.gameObject));
            var p = dm.transform.position;
            w.Write(p.x); w.Write(p.y);
            return w;
        }

        internal static void AnnounceDead(DamageManager dm)
        {
            if (Applying || ApplyingHit || !CoopFlow.InSharedWorld || !IsWorldObject(dm) || !dm.IsAlive) return;
            string scene = SceneManager.GetActiveScene().name;
            AddRecord(scene, dm.UID ?? "", KeyOf(dm.gameObject), dm.transform.position, Now);
            if (!Active) return;
            using var w = Begin(MsgType.ObjDestroyed, dm, out var ms);
            w.Write(Now);
            w.Flush();
            CoopSession.Instance.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void AnnounceHit(DamageManager dm, float amount, DamagesType type)
        {
            if (Applying || ApplyingHit || !Active || !IsWorldObject(dm) || amount <= 0f) return;
            using var w = Begin(MsgType.ObjHit, dm, out var ms);
            w.Write(amount);
            w.Write((int)type);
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
                if (scene != SceneManager.GetActiveScene().name) return;
                var target = Find(uid, key, pos);
                if (target == null) return;

                if ((MsgType)data[0] == MsgType.ObjHit) ReplayHit(target, r.ReadSingle(), (DamagesType)r.ReadInt32());
                else Destroy(target);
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
        private static void ReplayHit(DamageManager target, float amount, DamagesType type)
        {
            var pkg = new DamagePackage
            {
                Damage = amount,
                MinimumDamage = amount,
                PureDamage = true,
                Type = type,
                ActionAfterHit = true,
                Team = -1,
            };
            ApplyingHit = true;
            try { target.ApplyDamage(pkg); }
            finally { ApplyingHit = false; }
        }

        /// <summary>It broke on someone else's machine: break it here the same way (effect, no loot, no EXP).</summary>
        private static void Destroy(DamageManager target)
        {
            Applying = true;
            try
            {
                target.LastHit = null;
                target.HealthPoint = 0f;
                target.OnHPChange();
                if (target != null && target.IsAlive) target.Dead(copytransfrom: true);
            }
            finally { Applying = false; }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void BeforeDead(DamageManager __instance)
            {
                try { AnnounceDead(__instance); } catch (System.Exception e) { Plugin.Log.LogWarning($"Object sync: {e.Message}"); }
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
                    if (lost > 0f) AnnounceHit(__instance, lost, dm.Type);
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
