using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Monster corpses you can harvest (the game's DeadReplace object with a <see cref="ResourceHavest"/>), shared in
    /// the host's world. Whoever's machine the monster really died on (the map's controller, or a player alone there)
    /// announces the corpse; everyone in that map sees it, and anyone arriving later gets it from the host. Corpses
    /// last 60 s on the host's clock, whether or not anyone is in that map.
    ///  - Normal monster: the first player to harvest it gets it; it disappears for everyone else at once, and for the
    ///    looter when they have taken everything.
    ///  - Boss (IsBoss, a one-at-a-time spawn, or the only one of its kind placed in the map): every player can
    ///    harvest their own full share once; it goes away when every player has finished (or after 60 s).
    /// </summary>
    internal static class CorpseSync
    {
        private const float Life = 60f;

        private class Corpse
        {
            public string Id, Scene, NpcKey, Prefab;
            public Vector3 Pos;
            public float RotZ, Sx, Sy;
            public bool Boss;
            public int Res;
            public ulong Claimer;                                                 // normal corpse: who took it
            public readonly Dictionary<ulong, int> Left = new Dictionary<ulong, int>(); // boss: what each player has left
            public float Until;                                                   // host clock
        }

        // ---- host: every corpse in the world
        private static readonly Dictionary<string, Corpse> _all = new Dictionary<string, Corpse>();
        // ---- every machine: the corpses in our map
        private static readonly Dictionary<string, Corpse> _known = new Dictionary<string, Corpse>();
        private static readonly Dictionary<string, GameObject> _here = new Dictionary<string, GameObject>();
        private static readonly Dictionary<int, string> _idOfRoot = new Dictionary<int, string>();
        /// <summary>Corpses a copy of the controller's monster left here, waiting for the controller's word on them.</summary>
        private static readonly List<(GameObject go, string prefab, float at)> _pending = new List<(GameObject, string, float)>();
        /// <summary>Our own new corpses, announced once they have fallen into place.</summary>
        private static readonly List<(GameObject go, Corpse c, float at)> _toAnnounce = new List<(GameObject, Corpse, float)>();

        private static int _counter;
        private static int _sceneHandle = -1;
        private static bool _mapDone;
        private static float _nextAge;

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;
        private static bool IsHost => S != null && S.IsHost;
        private static string SceneName => HomeMaps.Current;

        // ================================================================== death

        private struct Dying { public NPCCharacter Npc; public float OldLife; public string Prefab; public Vector3 Pos; public bool Puppet; public bool Boss; public string Why; }
        private static readonly Stack<Dying> _dying = new Stack<Dying>();
        private static readonly HashSet<string> _odd = new HashSet<string>();

        private static bool Lootable(GameObject prefab) =>
            prefab != null && (prefab.GetComponentInChildren<ConsumeObject>(true) != null || prefab.GetComponentInChildren<ResourceHavest>(true) != null);

        private static readonly AccessTools.FieldRef<ConsumeObject, bool> Carved = AccessTools.FieldRefAccess<ConsumeObject, bool>("havesting");

        /// <summary>How many harvests are left on this corpse here.</summary>
        private static int LeftOn(GameObject root)
        {
            if (root == null) return 0;
            var co = root.GetComponentInChildren<ConsumeObject>(true);
            if (co != null) return Carved(co) ? 0 : 1;
            var rh = root.GetComponentInChildren<ResourceHavest>(true);
            return rh != null ? Mathf.Max(0, rh.Resource) : 0;
        }

        internal static void BeforeDead(DamageManager dm)
        {
            if (!CoopFlow.InSharedWorld || !(dm is NPCCharacter npc) || !npc.IsAlive) { _dying.Push(default); return; }
            if (!Lootable(npc.DeadReplace))
            {
                if (npc.GetComponentInChildren<ConsumeObject>(true) != null && _odd.Add(npc.NPCKey ?? ""))
                    Plugin.Log.LogInfo($"{npc.NPCKey} died: it has a carve spot on itself, not on a corpse object (not shared).");
                _dying.Push(default); return;
            }
            bool puppet = npc.GetComponent<MonsterPuppet>() != null;
            string why = puppet ? "" : BossReason(npc);
            _dying.Push(new Dying
            {
                Npc = npc, OldLife = npc.DeadLifeTime, Prefab = npc.DeadReplace.name, Pos = npc.transform.position,
                Puppet = puppet, Boss = why != null, Why = why,
            });
            npc.DeadLifeTime = 100000f; // we remove it (60 s, or once looted), not the game's few-second timer
        }

        internal static void AfterDead()
        {
            if (_dying.Count == 0) return;
            var d = _dying.Pop();
            if (d.Npc == null) return;
            d.Npc.DeadLifeTime = d.OldLife;
            var go = FindNewCorpse(d.Prefab, d.Pos);
            if (go == null) { Plugin.Log.LogInfo($"Corpse of {d.Npc.NPCKey}: not found after its death ({d.Prefab})."); return; }
            if (d.Puppet) { _pending.Add((go, d.Prefab, Time.unscaledTime)); return; }
            var c = new Corpse
            {
                Id = $"{Me:X}-{++_counter}", Scene = SceneName, NpcKey = d.Npc.NPCKey ?? "", Prefab = d.Prefab,
                Boss = d.Boss, Until = Time.unscaledTime + Life,
            };
            c.Res = Mathf.Max(1, LeftOn(go));
            Link(c, go);
            _toAnnounce.Add((go, c, Time.unscaledTime + 1.5f));
            Plugin.Log.LogInfo($"Corpse {c.Id} of {c.NpcKey} here ({(c.Boss ? "boss: everyone gets a share, " + d.Why : "not a boss: the first to carve it gets it")}).");
        }

        private static readonly HashSet<string> BossKeys = new HashSet<string> { "BOSS", "TIGER", "ELP" };

        /// <summary>Why this monster counts as a map boss (null = it doesn't).</summary>
        internal static string BossReason(NPCCharacter npc)
        {
            if (npc.IsBoss) return "the game marks it as a boss";
            string key = npc.NPCKey ?? "";
            if (BossKeys.Contains(key)) return "a known boss (" + key + ")";
            foreach (var bs in Object.FindObjectsOfType<BossSpawner>())
            {
                var b = bs != null && bs.Boss != null ? bs.Boss.GetComponent<NPCCharacter>() : null;
                if (b != null && b.NPCKey == key) return "this map's boss spawner";
            }
            foreach (var bk in Object.FindObjectsOfType<BossKilled>())
                if (bk != null && bk.KeyBoss == key) return "a boss the game tracks kills of";
            return null;
        }

        private static GameObject FindNewCorpse(string prefab, Vector3 pos)
        {
            string name = prefab + "(Clone)";
            GameObject best = null;
            float bestD = 6f;
            var parts = new List<Component>();
            parts.AddRange(Object.FindObjectsOfType<ConsumeObject>());
            parts.AddRange(Object.FindObjectsOfType<ResourceHavest>());
            foreach (var part in parts)
            {
                if (part == null) continue;
                var root = part.transform.root.gameObject;
                if (root.name != name || _idOfRoot.ContainsKey(root.GetInstanceID())) continue;
                bool pending = false;
                foreach (var p in _pending) if (p.go == root) pending = true;
                if (pending) continue;
                float dd = Vector2.Distance(root.transform.position, pos);
                if (dd < bestD) { bestD = dd; best = root; }
            }
            return best;
        }

        private static void Link(Corpse c, GameObject go)
        {
            _known[c.Id] = c;
            _here[c.Id] = go;
            _idOfRoot[go.GetInstanceID()] = c.Id;
        }

        // ================================================================== messages

        private static void Write(BinaryWriter w, Corpse c, int myLeft, float life)
        {
            w.Write(c.Scene); w.Write(c.Id); w.Write(c.NpcKey); w.Write(c.Prefab);
            w.Write(c.Pos.x); w.Write(c.Pos.y); w.Write(c.Pos.z); w.Write(c.RotZ); w.Write(c.Sx); w.Write(c.Sy);
            w.Write(c.Boss); w.Write(c.Res); w.Write(c.Claimer); w.Write(myLeft); w.Write(life);
        }

        private static void Announce(GameObject go, Corpse c)
        {
            if (go != null)
            {
                c.Pos = go.transform.position;
                c.RotZ = go.transform.eulerAngles.z;
                c.Sx = go.transform.localScale.x; c.Sy = go.transform.localScale.y;
            }
            else if (c.Sx == 0f) { c.Sx = 1f; c.Sy = 1f; }
            if (IsHost) _all[c.Id] = c;
            using var w = Protocol.BeginOwned(MsgType.CorpseNew, Me, out var ms);
            Write(w, c, -1, Mathf.Max(1f, c.Until - Time.unscaledTime));
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
        }

        private static void SendTake(Corpse c, int left)
        {
            using var w = Protocol.BeginOwned(MsgType.CorpseTake, Me, out var ms);
            w.Write(c.Scene); w.Write(c.Id); w.Write(left);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            if (IsHost) HostTake(c.Id, Me, left);
        }

        /// <summary>Host: a corpse is gone for good (time up, or nothing left for anyone).</summary>
        private static void HostRemove(string id, string why)
        {
            if (!_all.TryGetValue(id, out var c)) return;
            _all.Remove(id);
            Plugin.Log.LogInfo($"Corpse {id} of {c.NpcKey} in {c.Scene} removed for everyone ({why}).");
            using var w = Protocol.BeginOwned(MsgType.CorpseGone, Me, out var ms);
            w.Write(c.Scene); w.Write(id);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            RemoveLocal(c.Scene, id);
        }

        private static void HostTake(string id, ulong who, int left)
        {
            if (!_all.TryGetValue(id, out var c)) return;
            if (!c.Boss)
            {
                if (c.Claimer == 0) c.Claimer = who;
                if (c.Claimer == who) c.Res = left;
                if (left <= 0) HostRemove(id, "harvested");
                return;
            }
            c.Left[who] = left;
            var everyone = new List<ulong> { Me };
            foreach (var m in S.Members) everyone.Add(m.m_SteamID);
            foreach (var p in everyone) if (!c.Left.TryGetValue(p, out int l) || l > 0) return;
            HostRemove(id, "every player harvested it");
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                switch ((MsgType)data[0])
                {
                    case MsgType.CorpseNew: ReadNew(owner, r); break;
                    case MsgType.CorpseTake:
                    {
                        string scene = r.ReadString(), id = r.ReadString();
                        int left = r.ReadInt32();
                        if (IsHost) HostTake(id, owner, left);
                        if (scene != SceneName || !_known.TryGetValue(id, out var c)) return;
                        if (!c.Boss && owner != Me)
                        {
                            if (c.Claimer == 0) c.Claimer = owner;
                            if (c.Claimer != Me) { RemoveLocal(scene, id); Plugin.Log.LogInfo($"Corpse {id} was taken by another player."); }
                        }
                        break;
                    }
                    case MsgType.CorpseGone:
                    {
                        string scene = r.ReadString(), id = r.ReadString();
                        _all.Remove(id);
                        RemoveLocal(scene, id);
                        break;
                    }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Corpse sync: {e.Message}"); }
        }

        private static void ReadNew(ulong owner, BinaryReader r)
        {
            var c = new Corpse
            {
                Scene = r.ReadString(), Id = r.ReadString(), NpcKey = r.ReadString(), Prefab = r.ReadString(),
                Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), RotZ = r.ReadSingle(), Sx = r.ReadSingle(), Sy = r.ReadSingle(),
                Boss = r.ReadBoolean(), Res = r.ReadInt32(), Claimer = r.ReadUInt64(),
            };
            int myLeft = r.ReadInt32();
            float life = r.ReadSingle();
            c.Until = Time.unscaledTime + life;
            if (IsHost && !_all.ContainsKey(c.Id)) _all[c.Id] = c;
            if (c.Scene != SceneName || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            if (_here.TryGetValue(c.Id, out var have) && have != null) return;
            if (!c.Boss && c.Claimer != 0 && c.Claimer != Me) return;
            if (myLeft == 0) { ShowTaken(c); return; } // a boss share we already finished: still there, not for us
            Show(c, myLeft > 0 ? myLeft : c.Res);
        }

        /// <summary>Puts the corpse in our map: the one our copy of the monster just left, or a new one.</summary>
        private static void Show(Corpse c, int res)
        {
            GameObject go = null;
            string name = c.Prefab + "(Clone)";
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (p.go == null || p.prefab != c.Prefab || Vector2.Distance(p.go.transform.position, c.Pos) > 5f) continue;
                go = p.go;
                _pending.RemoveAt(i);
                break;
            }
            bool made = false;
            if (go == null)
            {
                var prefab = PrefabFor(c);
                if (prefab == null) { Plugin.Log.LogInfo($"Corpse {c.Id} of {c.NpcKey}: no '{c.Prefab}' here to show it with."); return; }
                go = Object.Instantiate(prefab, c.Pos, Quaternion.Euler(0f, 0f, c.RotZ));
                go.name = name;
                var db = go.GetComponent<DeadBody>();
                if (db != null) db.enabled = false; // no death sound / push: it has been lying there already
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>()) { rb.velocity = Vector2.zero; rb.angularVelocity = 0f; rb.isKinematic = true; }
                if (Mathf.Abs(c.Sx) > 0.01f) go.transform.localScale = new Vector3(c.Sx, c.Sy, go.transform.localScale.z);
                made = true;
            }
            var rh = go.GetComponentInChildren<ResourceHavest>(true);
            if (rh != null) { rh.Resource = res; rh.Visible(res); }
            var co = go.GetComponentInChildren<ConsumeObject>(true);
            if (co != null) Carved(co) = res <= 0;
            Link(c, go);
            Plugin.Log.LogInfo($"Corpse {c.Id} of {c.NpcKey} {(made ? "shown" : "matched to the one here")} at {c.Pos.x:0},{c.Pos.y:0}" +
                               $"{(c.Boss ? " (boss: our own share)" : "")}, {res} to harvest.");
        }

        /// <summary>Boss corpses whose share we took: still lying there for the others, but not ours to carve again.</summary>
        private static readonly HashSet<string> _shareDone = new HashSet<string>();

        private static void ShowTaken(Corpse c)
        {
            _shareDone.Add(c.Id);
            Show(c, 0); // nothing left for us in it...
            if (_here.TryGetValue(c.Id, out var go)) LookUntouched(go);
        }

        /// <summary>Roots of boss corpses whose share we took: they still look whole, and offer us nothing.</summary>
        private static readonly HashSet<int> _takenRoots = new HashSet<int>();

        /// <summary>...but it keeps its look (the game hides a used-up one) and shows no harvest button.</summary>
        private static void LookUntouched(GameObject root)
        {
            if (root == null) return;
            _takenRoots.Add(root.GetInstanceID());
            foreach (var rh in root.GetComponentsInChildren<ResourceHavest>(true)) { rh.picked = false; rh.Visible(rh.Resource); }
        }

        internal static bool IsTakenRoot(Component c) => c != null && _takenRoots.Count > 0 && _takenRoots.Contains(c.transform.root.gameObject.GetInstanceID());

        /// <summary>The game shows a harvested corpse as gone; one whose share we took stays as it was for us.</summary>
        internal static void KeepLook(ResourceHavest h)
        {
            if (!IsTakenRoot(h)) return;
            if (h.PickedObj != null && !h.PickedObj.activeSelf) h.PickedObj.SetActive(true);
            int n = Mathf.Max(1, h.ResourceMax);
            if (h.PickedPart != null) for (int i = 0; i < h.PickedPart.Length && i < n; i++) if (h.PickedPart[i] != null) h.PickedPart[i].SetActive(true);
        }

        private static GameObject PrefabFor(Corpse c)
        {
            foreach (var n in Resources.FindObjectsOfTypeAll<NPCCharacter>())
                if (n != null && n.NPCKey == c.NpcKey && n.DeadReplace != null && n.DeadReplace.name == c.Prefab) return n.DeadReplace;
            var t = GameTemplates.Find(c.NpcKey);
            var tn = t != null ? t.GetComponent<NPCCharacter>() : null;
            if (tn != null && tn.DeadReplace != null) return tn.DeadReplace;
            foreach (var co in Resources.FindObjectsOfTypeAll<ConsumeObject>())
                if (co != null && !co.gameObject.scene.IsValid() && co.transform.root.name == c.Prefab) return co.transform.root.gameObject;
            foreach (var rh in Resources.FindObjectsOfTypeAll<ResourceHavest>())
                if (rh != null && !rh.gameObject.scene.IsValid() && rh.transform.root.name == c.Prefab) return rh.transform.root.gameObject;
            return null;
        }

        private static void RemoveLocal(string scene, string id)
        {
            _known.Remove(id);
            if (!_here.TryGetValue(id, out var go)) return;
            _here.Remove(id);
            if (go != null) { _idOfRoot.Remove(go.GetInstanceID()); Object.Destroy(go); }
        }

        /// <summary>Host: a player walked into a map; send the corpses lying there.</summary>
        internal static void OnAsk(Steamworks.CSteamID from, byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
                string scene = r.ReadString();
                int n = 0;
                foreach (var c in _all.Values)
                {
                    if (c.Scene != scene) continue;
                    if (!c.Boss && c.Claimer != 0 && c.Claimer != from.m_SteamID) continue;
                    int myLeft = c.Boss && c.Left.TryGetValue(from.m_SteamID, out int l) ? l : -1;
                    using var w = Protocol.BeginOwned(MsgType.CorpseNew, Me, out var ms);
                    Write(w, c, myLeft, Mathf.Max(1f, c.Until - Time.unscaledTime));
                    w.Flush();
                    var bytes = ms.ToArray();
                    SteamTransport.Send(from, bytes, bytes.Length, reliable: true);
                    n++;
                }
                if (n > 0) Plugin.Log.LogInfo($"Sent {n} corpse(s) in {scene} to a player who just arrived.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Corpses (ask): {e.Message}"); }
        }

        // ================================================================== harvesting

        private static bool IsLocalPlayer(GameObject g)
        {
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            return p != null && g != null && g.transform.root == p.transform.root;
        }

        /// <summary>A monster's corpse (not a map's own pickable).</summary>
        internal static bool IsCorpse(Component part) => part != null && CorpseOf(part, out _) != null;

        private static Corpse CorpseOf(Component part, out GameObject root)
        {
            root = part != null ? part.transform.root.gameObject : null;
            if (root == null || !_idOfRoot.TryGetValue(root.GetInstanceID(), out var id)) return null;
            return _known.TryGetValue(id, out var c) ? c : null;
        }

        /// <summary>False = this harvest isn't ours to make (another player took it / our boss share is used up).</summary>
        internal static bool BeforeHarvest(Component part, GameObject consumer)
        {
            var c = CorpseOf(part, out var root);
            if (c == null || !IsLocalPlayer(consumer)) return true;
            if (_shareDone.Contains(c.Id)) return false; // our boss share is taken: the rest is the others'
            if (LeftOn(root) <= 0) return false;
            if (!c.Boss)
            {
                if (c.Claimer != 0 && c.Claimer != Me) { RemoveLocal(c.Scene, c.Id); return false; }
                c.Claimer = Me;
            }
            MonsterSync.DirectLoot = true; // what we carve goes into our bag, not onto the shared ground
            return true;
        }

        internal static void AfterHarvest(Component part, GameObject consumer)
        {
            MonsterSync.DirectLoot = false;
            var c = CorpseOf(part, out var root);
            if (c == null || !IsLocalPlayer(consumer)) return;
            int left = LeftOn(root);
            SendTake(c, left);
            if (left > 0) return;
            if (!c.Boss)
            {
                // All taken: gone (shortly, so the game finishes its harvest sound / animation).
                _here.Remove(c.Id); _known.Remove(c.Id);
                if (root != null) { _idOfRoot.Remove(root.GetInstanceID()); Object.Destroy(root, 1f); }
            }
            if (c.Boss)
            {
                // Our share is done; the corpse stays for whoever hasn't carved theirs yet.
                _shareDone.Add(c.Id);
                var keep = root;
                if (keep != null) LookUntouched(keep);
            }
            Plugin.Log.LogInfo($"Harvested all of corpse {c.Id} ({c.NpcKey}{(c.Boss ? ", our boss share" : "")}).");
        }

        // ================================================================== tick

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { if (_all.Count > 0 || _known.Count > 0) Clear(); return; }
            HostAge();
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) { _sceneHandle = -1; return; }
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _sceneHandle) { _sceneHandle = scene.handle; _mapDone = false; ClearLocal(); }
            if (!_mapDone && Time.timeSinceLevelLoad > 3f) { _mapDone = true; OnMapReady(); }

            for (int i = _toAnnounce.Count - 1; i >= 0; i--)
            {
                var a = _toAnnounce[i];
                if (Time.unscaledTime < a.at) continue;
                _toAnnounce.RemoveAt(i);
                if (!_known.ContainsKey(a.c.Id)) continue; // already harvested
                Announce(a.go, a.c);
            }
            // A copy's corpse the controller never claimed (old version / message lost): not ours to loot.
            for (int i = _pending.Count - 1; i >= 0; i--)
                if (_pending[i].go == null || Time.unscaledTime - _pending[i].at > 8f)
                {
                    if (_pending[i].go != null) { Plugin.Log.LogInfo("A corpse here was never shared by the map's controller; removed."); Object.Destroy(_pending[i].go); }
                    _pending.RemoveAt(i);
                }
            // Our copies if the host's word never comes (e.g. it left): don't keep them forever.
            List<string> late = null;
            foreach (var kv in _known) if (Time.unscaledTime > kv.Value.Until + 15f) (late ??= new List<string>()).Add(kv.Key);
            if (late != null) foreach (var id in late) RemoveLocal(SceneName, id);
        }

        private static void HostAge()
        {
            if (!IsHost || _all.Count == 0 || Time.unscaledTime < _nextAge) return;
            _nextAge = Time.unscaledTime + 1f;
            List<string> old = null;
            foreach (var kv in _all) if (Time.unscaledTime >= kv.Value.Until) (old ??= new List<string>()).Add(kv.Key);
            if (old != null) foreach (var id in old) HostRemove(id, "60 s passed");
        }

        private static void OnMapReady()
        {
            if (IsHost)
            {
                foreach (var c in new List<Corpse>(_all.Values))
                {
                    if (c.Scene != SceneName || _here.ContainsKey(c.Id)) continue;
                    if (!c.Boss && c.Claimer != 0 && c.Claimer != Me) continue;
                    int myLeft = c.Boss && c.Left.TryGetValue(Me, out int l) ? l : -1;
                    if (myLeft == 0) { ShowTaken(c); continue; }
                    Show(c, myLeft > 0 ? myLeft : c.Res);
                }
                return;
            }
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.CorpseAsk);
            w.Write(SceneName);
            w.Flush();
            S.SendToHost(ms.ToArray(), reliable: true);
        }

        private static void ClearLocal()
        {
            _known.Clear(); _here.Clear(); _idOfRoot.Clear(); _pending.Clear(); _toAnnounce.Clear();
        }

        private static void Clear() { _all.Clear(); _shareDone.Clear(); _takenRoots.Clear(); ClearLocal(); }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.Visible))]
            private static void AfterVisible(ResourceHavest __instance) { try { KeepLook(__instance); } catch { } }

            /// <summary>No harvest button on a boss corpse whose share we took.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(InteractiveTrigger), nameof(InteractiveTrigger.IsAvairable))]
            private static void AfterAvailable(InteractiveTrigger __instance, ref bool __result)
            {
                try { if (__result && IsTakenRoot(__instance)) __result = false; } catch { }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void BeforeDeadP(DamageManager __instance)
            {
                try { BeforeDead(__instance); } catch (System.Exception e) { _dying.Push(default); Plugin.Log.LogWarning($"Corpse (death): {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
            private static void AfterDeadP()
            {
                try { AfterDead(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Corpse (after death): {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(ConsumeObject), nameof(ConsumeObject.Havesting))]
            private static bool BeforeCarveP(ConsumeObject __instance, GameObject consumer)
            {
                try { return BeforeHarvest(__instance, consumer); } catch (System.Exception e) { Plugin.Log.LogWarning($"Corpse (carve): {e.Message}"); return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ConsumeObject), nameof(ConsumeObject.Havesting))]
            private static void AfterCarveP(ConsumeObject __instance, GameObject consumer, bool __runOriginal)
            {
                if (!__runOriginal) return;
                try { AfterHarvest(__instance, consumer); } catch (System.Exception e) { MonsterSync.DirectLoot = false; Plugin.Log.LogWarning($"Corpse (carved): {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.Havesting))]
            private static bool BeforeHarvestP(ResourceHavest __instance, GameObject consumer)
            {
                try { return BeforeHarvest(__instance, consumer); } catch (System.Exception e) { Plugin.Log.LogWarning($"Corpse (harvest): {e.Message}"); return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ResourceHavest), nameof(ResourceHavest.Havesting))]
            private static void AfterHarvestP(ResourceHavest __instance, GameObject consumer, bool __runOriginal)
            {
                if (!__runOriginal) return;
                try { AfterHarvest(__instance, consumer); } catch (System.Exception e) { Plugin.Log.LogWarning($"Corpse (harvested): {e.Message}"); }
            }
        }
    }
}
