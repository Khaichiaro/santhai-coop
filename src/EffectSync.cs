using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Every effect our own actions make (digging dirt, watering, scooping water, building dust, harvest sparkles,
    /// picking things up...) shows the same for everyone in the map.
    /// The game makes an effect by copying a prefab (Object.Instantiate). When that happens because of something our
    /// player did, we tell the others which prefab, where, and with which particles playing; they make a copy of the
    /// same prefab with only its looks (no game scripts, nothing that can hit, water or pick up), and remove it when
    /// ours goes away. Things already shown another way are left out: placed objects, items, characters, shots,
    /// skills, magic, weapon swings, hits, level up.
    /// </summary>
    internal static class EffectSync
    {
        private const float MaxDistance = 9f;
        private const float MaxLife = 20f;

        private static CoopSession S => CoopSession.Instance;
        private static PlayerCharacter LocalPlayer => Santhai.playerManager != null ? Santhai.playerManager.Player : null;
        private static bool Active => S != null && S.Peers.Count > 0 && CoopFlow.InSharedWorld && !Santhai.IsLoadingScene;

        private static int _inside;          // we are making a copy: not ours to send
        private static int _nextId = 1;
        private static readonly List<(GameObject go, GameObject prefab, int id)> _queue = new List<(GameObject, GameObject, int)>();
        private static readonly HashSet<int> _seen = new HashSet<int>();
        private static readonly Dictionary<(ulong, int), (GameObject go, float until)> _copies = new Dictionary<(ulong, int), (GameObject, float)>();
        private static int _logged;

        // ------------------------------------------------------------------ ours

        private static void Consider(Object original, Object result)
        {
            // (also alone in the world: then only logged, so it can be checked without a friend)
            if (_inside > 0 || result == null || original == null || S == null || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            var go = result as GameObject ?? (result as Component)?.gameObject;
            var prefab = original as GameObject ?? (original as Component)?.gameObject;
            if (go == null || prefab == null || prefab.scene.IsValid()) return; // only copies of prefabs (effects), not of scene objects
            var player = LocalPlayer;
            if (player == null) return;
            var pos = go.transform.position;
            float dist = Vector2.Distance(pos, player.transform.position);
            // The controller's monster shooting: its arrow / muzzle flash live on the others' screens (their copies don't shoot).
            if (CombatSync.MonsterShooting > 0)
            {
                if (_seen.Add(go.GetInstanceID()) && go.GetComponent<CharacterSystem>() == null) LiveSync.TrackHelper(go, prefab.name);
                return;
            }
            // A skill's own object (the cart, the duel ring, a buff on us, a meteor...): live on everyone's screen for
            // as long as it lasts, if it is ours (made by our skill / our helper's code).
            var skill = go.GetComponent<SkillBase>();
            if (skill != null)
            {
                if (dist > 60f || !_seen.Add(go.GetInstanceID())) return;
                string by = LiveSync.Running > 0 && LiveSync.Suppress == 0 ? null : ByOurPlayer(dist);
                if (by == null || by.Contains("UseSkill") || by.Contains("MagicAttack") || by.Contains("ThrowObject"))
                    LiveSync.TrackSkill(go, prefab.name, go.transform.parent != null && go.transform.parent == player.transform);
                else if (_skipLogged < 80 && _skipNames.Add(prefab.name)) { _skipLogged++; Plugin.Log.LogInfo($"Skill object not sent: {prefab.name} ({by})"); }
                return;
            }
            if (dist > (LiveSync.Running > 0 ? 80f : MaxDistance)) return; // our helpers / skill objects reach further (a star falls from high up)
            if (!_seen.Add(go.GetInstanceID())) return;
            string why = Excluded(go);
            if (why == null && go.GetComponentInChildren<Renderer>(true) == null && !HasLight(go))
                why = "nothing to see (a sound only: the game plays those as 2D, everyone would hear it at full volume)";
            if (why == null) why = LiveSync.Running > 0 && LiveSync.Suppress == 0 ? null : ByOurPlayer(dist);
            if (why != null)
            {
                if (_skipLogged < 80 && _skipNames.Add(prefab.name)) { _skipLogged++; Plugin.Log.LogInfo($"Effect not sent: {prefab.name} ({why})"); }
                return;
            }
            int id = _nextId++;
            _queue.Add((go, prefab, id));
        }

        private static int _skipLogged;
        private static readonly HashSet<string> _skipNames = new HashSet<string>();

        private static bool HasLight(GameObject go)
        {
            foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true)) if (mb != null && IsLight(mb.GetType())) return true;
            return false;
        }

        /// <summary>The game's 2D lights (Smart Lighting 2D), not the game scripts that drive them.</summary>
        internal static bool IsLight(System.Type t) =>
            t.Name == "Light2D" || t.Name == "HardLight2D" || t.Name == "LightSprite2D" || t.Name == "LightingSource2D";

        /// <summary>Shown another way already (or not an effect at all).</summary>
        private static string Excluded(GameObject go)
        {
            if (go.name.StartsWith("Coop_") || go.name.StartsWith("SanthaiCoop")) return "ours";
            if (go.GetComponent<ObjectPlaced>() != null) return "placed object (synced)";
            if (go.GetComponent<FXTextUp>() != null) return "a number / text (sent as text)";
            if (go.GetComponentInChildren<ResourceHavest>(true) != null || go.GetComponent<DeadBody>() != null || go.name.Contains("_Dead"))
                return "a corpse / something to pick (synced)";
            if (go.GetComponent<Aim>() != null && Santhai.gameData != null && Santhai.gameData.AimObj != null && go.name.StartsWith(Santhai.gameData.AimObj.name))
                return "a quest marker (each player has their own)";
            if (go.layer == 5 || go.GetComponentInChildren<GUIInteractive>(true) != null) return "our own on-screen prompt / UI";
            if (go.GetComponent<ItemDrop>() != null) return "item (synced)";
            if (go.GetComponentInChildren<CharacterSystem>(true) != null) return "character";
            if (go.GetComponent<DamageManager>() != null && go.GetComponent<DamageObject>() == null) return "breakable (synced)";
            return null;
        }

        /// <summary>Whose code made it, by type name: our player and what it uses (equipment, skills, buildings...).</summary>
        private static bool PlayerSide(string n) =>
            n.StartsWith("Player") || n.StartsWith("Character") || n.StartsWith("Item") || n.Contains("Skill") ||
            n.StartsWith("Construction") || n.StartsWith("Well") || n.StartsWith("Interactive") || n.StartsWith("Weapon") ||
            n.StartsWith("Plant") || n.StartsWith("Buff") || n.StartsWith("Consume") || n.StartsWith("Object") || n.StartsWith("GUI");

        private static readonly HashSet<string> SkipMethods = new HashSet<string>
        {
            // shown another way already: shots, magic, level up, swing trails, the skill object itself, monster hits
            "ThrowObject", "MagicAttack", "PlayLevelUPSound", "DoSwing", "UseSkill", "ApplyDamage", "OnHit", "TakeDamage",
        };

        /// <summary>Null when made because of something our own player did (not a monster, a villager, or our syncing).</summary>
        /// <summary>Set while our own player takes a hit: its flash, number and blood are ours to show.</summary>
        internal static int Hurt;

        private static string ByOurPlayer(float dist, bool sound = false)
        {
            if (Hurt > 0) return null;
            // A tree / rock breaking: every screen replays the break itself (its leaves, sound, falling remains).
            if (WorldObjectSync.Breaking > 0) return "a world object breaking (replayed on every screen)";
            bool player = false, strong = false, npc = false; string npcName = null;
            var st = new StackTrace(3, false);
            for (int i = 0; i < st.FrameCount; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                var t = m?.DeclaringType;
                if (t == null) continue;
                if (t == typeof(EffectSync) || t.DeclaringType == typeof(EffectSync)) continue; // this check itself
                string ns = t.Namespace ?? "";
                if (ns.StartsWith("SanthaiCoop")) return "made by our syncing";
                string n = t.Name;
                if (sound && (n.StartsWith("GUI") || n == "PlayerHUD" || n.Contains("Dialog") || m.Name.Contains("ButtonSound") || m.Name.Contains("ErrorSound")))
                    return "menu sound";
                if (SkipMethods.Contains(m.Name)) return "shown another way (" + m.Name + ")";
                if (n == "NPCCharacter" || n == "AIController" || n.StartsWith("NPC") || n.StartsWith("Monster") || n.StartsWith("Boss"))
                { if (!npc) { npc = true; npcName = n; } continue; }
                if (PlayerSide(n)) { player = true; strong = true; }
                // the buffalo plowing for us (the game drives it on our machine): its dirt and dust are ours
                else if (n == "AnimalDiger" && AnimalSync.Plowed() != null) { player = true; strong = true; }
                // a skill's own code (also its delayed parts: coroutines are nested classes of the skill)
                else if (t.IsSubclassOf(typeof(SkillBase)) || (t.DeclaringType != null && t.DeclaringType.IsSubclassOf(typeof(SkillBase)))) { player = true; strong = true; }
                else if (n == "CharacterSystem" && dist <= 4f) player = true;
            }
            // An NPC's own reaction to something our player did (petting a dog: its hearts, talking, feeding): ours to
            // show. An NPC acting on its own (a monster near us): not ours.
            if (npc) return strong ? null : "a monster / villager's (" + npcName + ")";
            return player ? null : "not from our player (" + Top(st) + ")";
        }

        private static string Top(StackTrace st)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0, k = 0; i < st.FrameCount && k < 4; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                if (m?.DeclaringType == null || (m.DeclaringType.Namespace ?? "").StartsWith("UnityEngine")) continue;
                if (k++ > 0) sb.Append(" < ");
                sb.Append(m.DeclaringType.Name).Append('.').Append(m.Name);
            }
            return sb.ToString();
        }

        // ---- moving effects (thrown things, flying sparks): where ours is now, 10x a second
        private static readonly List<(GameObject go, int id, Vector3 pos, float rot, float sx)> _moving = new List<(GameObject, int, Vector3, float, float)>();
        private static float _nextMove;

        private static void StreamMoves()
        {
            if (_moving.Count == 0 || Time.unscaledTime < _nextMove) return;
            _nextMove = Time.unscaledTime + 0.1f;
            var s = S;
            for (int i = _moving.Count - 1; i >= 0; i--)
            {
                var m = _moving[i];
                if (m.go == null) { _moving.RemoveAt(i); continue; }
                var t = m.go.transform;
                var p = t.position; float rz = t.eulerAngles.z, sx = t.lossyScale.x;
                if ((p - m.pos).sqrMagnitude < 0.0004f && Mathf.Abs(Mathf.DeltaAngle(rz, m.rot)) < 1f && Mathf.Abs(sx - m.sx) < 0.01f) continue;
                _moving[i] = (m.go, m.id, p, rz, sx);
                if (s == null || s.Peers.Count == 0) continue;
                using var w = Protocol.BeginOwned(MsgType.EffectMove, s.Me.m_SteamID, out var ms);
                w.Write(m.id); w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(rz); w.Write(sx);
                w.Flush();
                s.SendOwned(ms.ToArray(), reliable: false);
            }
        }

        private static readonly Dictionary<(ulong, int), (Vector3 pos, float rot, float sx)> _moveTo = new Dictionary<(ulong, int), (Vector3, float, float)>();

        private static void MoveCopies()
        {
            if (_moveTo.Count == 0) return;
            float k = 1f - Mathf.Exp(-20f * Time.deltaTime);
            List<(ulong, int)> gone = null;
            foreach (var kv in _moveTo)
            {
                if (!_copies.TryGetValue(kv.Key, out var c) || c.go == null) { (gone ??= new List<(ulong, int)>()).Add(kv.Key); continue; }
                var t = c.go.transform;
                var to = kv.Value;
                t.position = (t.position - to.pos).sqrMagnitude > 16f ? to.pos : Vector3.Lerp(t.position, to.pos, k);
                t.rotation = Quaternion.Slerp(t.rotation, Quaternion.Euler(0f, 0f, to.rot), k);
                var ls = t.localScale;
                float want = to.sx / (t.parent != null ? t.parent.lossyScale.x : 1f);
                if (Mathf.Abs(ls.x - want) > 0.01f) t.localScale = new Vector3(want, ls.y, ls.z);
            }
            if (gone != null) foreach (var g in gone) _moveTo.Remove(g);
        }

        internal static void Tick()
        {
            StreamMoves();
            MoveCopies();
            if (_queue.Count > 0)
            {
                var list = _queue.ToArray();
                _queue.Clear();
                foreach (var q in list)
                {
                    if (q.go == null || !q.go.activeInHierarchy) continue;
                    if (Active) Send(q.go, q.prefab, q.id);
                    else if (_logged < 40) { _logged++; Plugin.Log.LogInfo($"Effect (alone, not sent): {q.prefab.name}"); }
                }
            }
            if (_seen.Count > 5000) _seen.Clear();
            if (_copies.Count > 0)
            {
                List<(ulong, int)> old = null;
                foreach (var kv in _copies)
                    if (kv.Value.go == null || Time.unscaledTime > kv.Value.until) (old ??= new List<(ulong, int)>()).Add(kv.Key);
                if (old != null) foreach (var k in old) { var g = _copies[k].go; if (g != null) Object.Destroy(g); _copies.Remove(k); }
            }
        }

        private static void Send(GameObject go, GameObject prefab, int id)
        {
            var s = S;
            var player = LocalPlayer;
            if (s == null || player == null) return;
            var t = go.transform;
            var root = player.transform;
            bool onPlayer = t.IsChildOf(root);
            // On our body: on the same body part of our figure on their screen (head, hand...), in its own terms.
            string part = onPlayer && t.parent != null && t.parent != root ? PlayerSync.PathOf(t.parent, root) : "";
            Vector3 pos = onPlayer ? t.localPosition : t.position;
            Vector3 scale = onPlayer ? t.localScale : t.lossyScale;
            var ps = go.GetComponentsInChildren<ParticleSystem>(true);
            uint playing = 0;
            for (int i = 0; i < ps.Length && i < 32; i++) if (ps[i].isPlaying) playing |= 1u << i;

            using var w = Protocol.BeginOwned(MsgType.EffectSpawn, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(id);
            w.Write(prefab.name);
            w.Write(prefab.transform.childCount);
            w.Write(onPlayer);
            if (onPlayer) w.Write(part);
            w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
            var e = onPlayer ? t.localEulerAngles : t.eulerAngles;
            w.Write(e.x); w.Write(e.y); w.Write(e.z);
            w.Write(scale.x); w.Write(scale.y); w.Write(scale.z);
            w.Write(playing);
            w.Write(go.activeSelf);
            var srs = go.GetComponentsInChildren<SpriteRenderer>(true);
            int nc = Mathf.Min(srs.Length, 16);
            w.Write((byte)nc);
            for (int i = 0; i < nc; i++) { Color32 c = srs[i].color; w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a); w.Write((short)srs[i].sortingOrder); w.Write(srs[i].sprite != null ? srs[i].sprite.name : ""); }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            go.AddComponent<EffectTracker>().Id = id;
            LiveSync.TrackEffect(go, id, onPlayer); // where it goes and how it changes (lights fading...), every frame
            if (_logged < 40) { _logged++; Plugin.Log.LogInfo($"Effect shown to the others: {prefab.name}{(onPlayer ? " (on us)" : "")}"); }
        }

        /// <summary>Our copy of a friend's effect (null if none).</summary>
        internal static GameObject CopyOf(ulong owner, int id) => _copies.TryGetValue((owner, id), out var c) ? c.go : null;

        /// <summary>A copy followed live: it lasts as long as theirs (its goodbye message removes it), not a fixed time.</summary>
        internal static void KeepLive(ulong owner, int id)
        {
            if (_copies.TryGetValue((owner, id), out var c) && c.go != null) _copies[(owner, id)] = (c.go, Time.unscaledTime + 600f);
        }

        internal static void Gone(int id)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0 || !CoopFlow.InSharedSession) return;
            using var w = Protocol.BeginOwned(MsgType.EffectGone, s.Me.m_SteamID, out var ms);
            w.Write(id);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        // ------------------------------------------------------------------ theirs

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if ((MsgType)data[0] == MsgType.EffectSound) { PlaySound(r); return; }
                if ((MsgType)data[0] == MsgType.EffectText) { ShowText(r); return; }
                if ((MsgType)data[0] == MsgType.EffectSpeech) { ShowSpeech(owner, r); return; }
                if ((MsgType)data[0] == MsgType.EffectMove)
                {
                    int mid = r.ReadInt32();
                    var mp = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    float rz = r.ReadSingle(), sx = r.ReadSingle();
                    if (_copies.ContainsKey((owner, mid))) _moveTo[(owner, mid)] = (mp, rz, sx);
                    return;
                }
                if ((MsgType)data[0] == MsgType.EffectGone)
                {
                    int gid = r.ReadInt32();
                    if (_copies.TryGetValue((owner, gid), out var c)) { if (c.go != null) Object.Destroy(c.go); _copies.Remove((owner, gid)); }
                    return;
                }
                string scene = r.ReadString();
                int id = r.ReadInt32();
                string name = r.ReadString();
                int children = r.ReadInt32();
                bool onPlayer = r.ReadBoolean();
                string part = onPlayer ? r.ReadString() : "";
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var euler = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var scale = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                uint playing = r.ReadUInt32();
                bool active = r.ReadBoolean();
                int nc = r.ReadByte();
                var colors = new Color32[nc]; var orders = new short[nc]; var sprites = new string[nc];
                for (int i = 0; i < nc; i++) { colors[i] = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte()); orders[i] = r.ReadInt16(); sprites[i] = r.ReadString(); }
                if (!active) return; // made switched off (aim pointers...): nothing to show
                if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || scene != HomeMaps.Current) return;
                var prefab = FindPrefab(name, children);
                if (prefab == null) return;
                Transform parent = null;
                if (onPlayer)
                {
                    var av = PlayerSync.Instance != null ? PlayerSync.Instance.AvatarRoot(owner) : null;
                    if (av == null) return;
                    parent = string.IsNullOrEmpty(part) ? av.transform : (av.transform.Find(part) ?? av.transform);
                }
                var copy = MakeCopy(prefab, pos, Quaternion.Euler(euler), scale, parent, playing, onPlayer);
                if (copy != null && nc > 0)
                {
                    // colours their game gave it (blood stains, tints): set by a script the copy doesn't have
                    var srs = copy.GetComponentsInChildren<SpriteRenderer>(true);
                    for (int i = 0; i < nc && i < srs.Length; i++)
                    {
                        srs[i].color = colors[i];
                        srs[i].sortingOrder = orders[i]; // drawn where theirs is (a stain over the face, not behind it)
                        if (!string.IsNullOrEmpty(sprites[i]) && (srs[i].sprite == null || srs[i].sprite.name != sprites[i]))
                        {
                            var sp = FindSprite(sprites[i]);
                            if (sp != null) srs[i].sprite = sp;
                        }
                    }
                }
                if (copy != null) _copies[(owner, id)] = (copy, Time.unscaledTime + MaxLife);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Effect: {e.Message}"); }
        }

        internal static GameObject MakeCopy(GameObject prefab, Vector3 pos, Quaternion rot, Vector3 scale, Transform parent, uint playing, bool local = false)
        {
            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false);
            _inside++;
            try
            {
                var copy = Object.Instantiate(prefab, staging.transform, false);
                copy.name = "SanthaiCoop.Fx " + prefab.name;
                bool wall = IceWallSync.IsWall(prefab);
                var wallPart = wall ? IceWallSync.Before(copy) : default;
                Strip(copy, keepSolid: wall);
                if (wall) IceWallSync.After(copy, wallPart);
                copy.transform.SetParent(parent, false);
                if (local)
                {
                    copy.transform.localPosition = pos;
                    copy.transform.localRotation = rot;
                    copy.transform.localScale = scale;
                }
                else
                {
                    copy.transform.SetPositionAndRotation(pos, rot);
                    var ps = parent != null ? parent.lossyScale : Vector3.one;
                    copy.transform.localScale = new Vector3(Div(scale.x, ps.x), Div(scale.y, ps.y), Div(scale.z, ps.z));
                }
                copy.SetActive(true);
                var systems = copy.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < systems.Length && i < 32; i++)
                {
                    bool on = (playing & (1u << i)) != 0;
                    if (on && !systems[i].isPlaying) systems[i].Play(false);
                    else if (!on && systems[i].isPlaying) systems[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
                return copy;
            }
            finally { _inside--; Object.Destroy(staging); }
        }

        private static float Div(float a, float b) => Mathf.Abs(b) < 1e-4f ? a : a / b;

        /// <summary>Only the looks and the sound stay: no game script, collider or body (an ice wall keeps its colliders and body).</summary>
        private static void Strip(GameObject go, bool keepSolid = false)
        {
            for (int pass = 0; pass < 4; pass++)
            {
                bool any = false;
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                {
                    if (c == null || c is Transform) continue;
                    var t = c.GetType();
                    bool unity = t.Namespace != null && t.Namespace.StartsWith("UnityEngine");
                    bool physics = t.Name.Contains("Collider") || t.Name.StartsWith("Rigidbody") || t.Name.Contains("Joint") || t.Name.Contains("Effector");
                    if (unity && !physics) continue;
                    if (unity && keepSolid && (c is Collider2D || c is Rigidbody2D)) continue;
                    if (!unity && IsLight(t)) continue; // 2D lights
                    try { Object.DestroyImmediate(c); any = true; } catch { }
                }
                if (!any) break;
            }
        }

        private static Dictionary<string, List<GameObject>> _prefabs;
        private static float _prefabsAt = -999f;

        internal static GameObject FindPrefab(string name, int children)
        {
            if (_prefabs == null || (!_prefabs.ContainsKey(name) && Time.unscaledTime - _prefabsAt > 5f))
            {
                _prefabs = new Dictionary<string, List<GameObject>>();
                foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>())
                {
                    if (g == null || g.scene.IsValid() || g.transform.parent != null) continue;
                    if (!_prefabs.TryGetValue(g.name, out var l)) _prefabs[g.name] = l = new List<GameObject>();
                    l.Add(g);
                }
                _prefabsAt = Time.unscaledTime;
            }
            if (!_prefabs.TryGetValue(name, out var list) || list.Count == 0) return null;
            foreach (var g in list) if (g != null && g.transform.childCount == children) return g;
            foreach (var g in list) if (g != null) return g;
            return null;
        }

        // ------------------------------------------------------------------ sounds of our actions

        private static int _soundDepth;
        private static readonly Dictionary<string, float> _soundAt = new Dictionary<string, float>();
        private static Dictionary<string, AudioClip> _clips;
        private static float _clipsAt = -999f;

        private static void ConsiderSound(AudioClip clip, Vector3? at, float volume)
        {
            if (_inside > 0 || clip == null || !Active) return;
            var player = LocalPlayer;
            if (player == null) return;
            var pos = at ?? player.transform.position;
            if (Vector2.Distance(pos, player.transform.position) > MaxDistance * 2f) return;
            if (_soundAt.TryGetValue(clip.name, out float last) && Time.unscaledTime - last < 0.05f) return;
            if (!(LiveSync.Running > 0 && LiveSync.Suppress == 0) && ByOurPlayer(0f, sound: true) != null) return;
            _soundAt[clip.name] = Time.unscaledTime;
            var s = S;
            using var w = Protocol.BeginOwned(MsgType.EffectSound, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(clip.name);
            w.Write(!at.HasValue); // a 2D sound: heard at our player
            w.Write(pos.x); w.Write(pos.y);
            // How loud, compared with this player's effects volume (the listener's own setting is the most they hear).
            w.Write(Mathf.Clamp01(volume / Mathf.Max(Santhai.SFXVolume, 0.01f)));
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
        }

        /// <summary>Their sound, as loud as it would be from where they stand (quieter the further away, gone past 20 m).</summary>
        private static void PlaySound(BinaryReader r)
        {
            string scene = r.ReadString(), name = r.ReadString();
            bool flat = r.ReadBoolean();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            float volume = r.ReadSingle();
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || scene != HomeMaps.Current) return;
            var me = LocalPlayer;
            if (me == null) return;
            float fall = Mathf.Clamp01(1f - Vector2.Distance(me.transform.position, pos) / 20f);
            if (fall < 0.03f) return;
            var clip = FindClip(name);
            if (clip == null) return;
            // The game's effects volume x our "friends' sounds" setting x how near they are.
            float vol = Santhai.SFXVolume * Mathf.Clamp01(Plugin.FriendVolume.Value) * Mathf.Clamp01(volume) * fall * fall;
            if (vol < 0.01f) return;
            pos.z = me.transform.position.z;
            // Our own source, low priority: the others' sounds never take the place of our own game's.
            var go = new GameObject("SanthaiCoop.Sound " + name);
            go.transform.position = pos;
            var src = go.AddComponent<AudioSource>();
            src.clip = clip; src.volume = vol; src.spatialBlend = 0f; src.priority = 220; src.loop = false;
            src.Play();
            Object.Destroy(go, clip.length + 0.2f);
        }

        private static Dictionary<string, Sprite> _spriteIdx;
        private static float _spritesAt = -999f;

        /// <summary>
        /// A picture's name plus the sheet it is cut from: the game has several pictures with one name (the same
        /// bag in another colour), the name alone picked whichever came first.
        /// </summary>
        internal static string SpriteKey(Sprite sp) =>
            sp == null ? "" : sp.texture != null ? sp.name + (char)31 + sp.texture.name : sp.name;

        internal static Sprite FindSprite(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (_spriteIdx == null || (!_spriteIdx.ContainsKey(key) && Time.unscaledTime - _spritesAt > 5f))
            {
                _spriteIdx = new Dictionary<string, Sprite>();
                foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sp == null) continue;
                    if (!_spriteIdx.ContainsKey(sp.name)) _spriteIdx[sp.name] = sp;
                    string full = SpriteKey(sp);
                    if (!_spriteIdx.ContainsKey(full)) _spriteIdx[full] = sp;
                }
                _spritesAt = Time.unscaledTime;
            }
            if (_spriteIdx.TryGetValue(key, out var s)) return s;
            int cut = key.IndexOf((char)31);
            return cut > 0 && _spriteIdx.TryGetValue(key.Substring(0, cut), out s) ? s : null;
        }

        /// <summary>The name part of a picture key (to compare with what a renderer shows).</summary>
        internal static bool SameSprite(Sprite sp, string key) => sp == null ? string.IsNullOrEmpty(key) : SpriteKey(sp) == key || sp.name == key;

        private static AudioClip FindClip(string name)
        {
            if (_clips == null || (!_clips.ContainsKey(name) && Time.unscaledTime - _clipsAt > 5f))
            {
                _clips = new Dictionary<string, AudioClip>();
                foreach (var c in Resources.FindObjectsOfTypeAll<AudioClip>()) if (c != null && !_clips.ContainsKey(c.name)) _clips[c.name] = c;
                _clipsAt = Time.unscaledTime;
            }
            return _clips.TryGetValue(name, out var clip) ? clip : null;
        }

        // ------------------------------------------------------------------ numbers and words over our player

        private static float _popSize = 7f, _popRot = 10f, _popSpeed = 0.5f;
        private static bool _popFx, _popOutline = true;

        private static void ConsiderText(byte kind, string text, Vector3 pos, Color color)
        {
            if (_inside > 0 || !Active || string.IsNullOrEmpty(text)) return;
            var player = LocalPlayer;
            if (player == null || Vector2.Distance(pos, player.transform.position) > MaxDistance) return;
            if (ByOurPlayer(0f) != null) return;
            var s = S;
            using var w = Protocol.BeginOwned(MsgType.EffectText, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current); w.Write(kind); w.Write(text);
            w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
            w.Write(color.r); w.Write(color.g); w.Write(color.b); w.Write(color.a);
            w.Write(_popSize); w.Write(_popRot); w.Write(_popSpeed); w.Write(_popFx); w.Write(_popOutline);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static void ShowText(BinaryReader r)
        {
            string scene = r.ReadString(); byte kind = r.ReadByte(); string text = r.ReadString();
            var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            var color = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float size = r.ReadSingle(), rot = r.ReadSingle(), speed = r.ReadSingle(); bool fx = r.ReadBoolean(), outline = r.ReadBoolean();
            var em = Santhai.emotion;
            if (em == null || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene || scene != HomeMaps.Current) return;
            _inside++;
            try
            {
                switch (kind) // blood comes separately (as an effect)
                {
                    case 0: em.SpawnDamageText(text, pos, null, color, color, 0, false); break;
                    case 1: em.SpawnCriticalDamageText(text, pos, 1, color, 0, false); break;
                    case 2: em.SpawnCreatureCriticalDamageText(text, pos, 1, color, 0, false); break;
                    case 3: em.SpawnMissText(text, pos); break;
                    default: em.SpawnPopUpText(text, pos, color, fx, outline, size, rot, speed); break;
                }
            }
            finally { _inside--; }
        }

        /// <summary>What our character says (top right: "name : ouch!") - the others read it too.</summary>
        private static void ConsiderSpeech(string text, Sprite icon, string stack, float life, bool perm)
        {
            if (_inside > 0 || !Active || string.IsNullOrEmpty(text) || Santhai.gameData == null) return;
            if (icon == null || icon != Santhai.gameData.PlayerIcon || !text.Contains(" : ")) return;
            var s = S;
            using var w = Protocol.BeginOwned(MsgType.EffectSpeech, s.Me.m_SteamID, out var ms);
            w.Write(text); w.Write(stack ?? ""); w.Write(life); w.Write(perm);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static void ShowSpeech(ulong owner, BinaryReader r)
        {
            string text = r.ReadString(), stack = r.ReadString(); float life = r.ReadSingle(); bool perm = r.ReadBoolean();
            if (!CoopFlow.InSharedWorld || Santhai.gameData == null) return;
            _inside++;
            try { Santhai.AddActionText(text, Santhai.gameData.PlayerIcon, "coop_" + owner + "_" + stack, life, perm); }
            finally { _inside--; }
        }

        internal static void Clear()
        {
            foreach (var c in _copies.Values) if (c.go != null) Object.Destroy(c.go);
            _copies.Clear();
            _queue.Clear();
        }

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPostfix, HarmonyPatch(typeof(Object), nameof(Object.Instantiate), typeof(Object), typeof(Vector3), typeof(Quaternion))]
            private static void A(Object original, Object __result) => Safe(original, __result);

            [HarmonyPostfix, HarmonyPatch(typeof(Object), nameof(Object.Instantiate), typeof(Object), typeof(Vector3), typeof(Quaternion), typeof(Transform))]
            private static void B(Object original, Object __result) => Safe(original, __result);

            [HarmonyPostfix, HarmonyPatch(typeof(Object), nameof(Object.Instantiate), typeof(Object))]
            private static void C(Object original, Object __result) => Safe(original, __result);

            [HarmonyPostfix, HarmonyPatch(typeof(Object), nameof(Object.Instantiate), typeof(Object), typeof(Transform), typeof(bool))]
            private static void D(Object original, Object __result) => Safe(original, __result);

            internal static void Safe(Object original, Object result)
            {
                try { Consider(original, result); }
                catch (System.Exception e) { if (_logged < 60) { _logged++; Plugin.Log.LogWarning($"Effect check: {e.Message}"); } }
            }
        }

        [HarmonyPatch]
        private static class SoundPatches
        {
            /// <summary>A 2D sound the game really plays (repeats it holds back never get here).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), "playSound", typeof(AudioClip), typeof(float))]
            private static void Played2D(AudioClip clip, float volume) { try { ConsiderSound(clip, null, volume); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.Play3DSound), typeof(AudioClip), typeof(Vector3), typeof(float), typeof(int), typeof(bool), typeof(float))]
            private static void Played3D(AudioClip sound, Vector3 position, float volume, bool loop) { try { if (!loop) ConsiderSound(sound, position, volume); } catch { } }

            [HarmonyPostfix, HarmonyPatch(typeof(EmotionManager), nameof(EmotionManager.SpawnDamageText))]
            private static void T0(string text, Vector3 position, Color textColor) { try { ConsiderText(0, text, position, textColor); } catch { } }
            [HarmonyPostfix, HarmonyPatch(typeof(EmotionManager), nameof(EmotionManager.SpawnCriticalDamageText))]
            private static void T1(string text, Vector3 position) { try { ConsiderText(1, text, position, Color.yellow); } catch { } }
            [HarmonyPostfix, HarmonyPatch(typeof(EmotionManager), nameof(EmotionManager.SpawnCreatureCriticalDamageText))]
            private static void T2(string text, Vector3 position) { try { ConsiderText(2, text, position, Color.red); } catch { } }
            [HarmonyPostfix, HarmonyPatch(typeof(EmotionManager), nameof(EmotionManager.SpawnMissText))]
            private static void T3(string text, Vector3 position) { try { ConsiderText(3, text, position, Color.white); } catch { } }
            [HarmonyPostfix, HarmonyPatch(typeof(EmotionManager), nameof(EmotionManager.SpawnPopUpText))]
            private static void T4(string text, Vector3 position, Color textColor, bool showFx, bool outLine, float fontSize, float rotation, float speedY)
            {
                try
                {
                    _popSize = fontSize; _popRot = rotation; _popSpeed = speedY; _popFx = showFx; _popOutline = outLine;
                    ConsiderText(4, text, position, textColor);
                }
                catch { }
                finally { _popSize = 7f; _popRot = 10f; _popSpeed = 0.5f; _popFx = false; _popOutline = true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(Santhai), nameof(Santhai.AddActionText), typeof(string), typeof(Sprite), typeof(string), typeof(float), typeof(bool))]
            private static void Said(string text, Sprite icon, string stackID, float lifeTime, bool permanence)
            { try { ConsiderSpeech(text, icon, stackID, lifeTime, permanence); } catch { } }

            /// <summary>Our player is being hit: its flash, damage number and blood go to the others too.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.ApplyDamage))]
            private static void InHurt(PlayerCharacter __instance, out bool __state)
            {
                __state = __instance != null && __instance == LocalPlayer;
                if (__state) Hurt++;
            }
            [HarmonyFinalizer, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.ApplyDamage))]
            private static void OutHurt(bool __state) { if (__state) Hurt--; }
        }

        /// <summary>
        /// Instantiate&lt;T&gt;(T) makes its copy itself (not through the ones above). Mono shares one body of it for
        /// every class T (GameObject, a component, a ScriptableObject...): the hook is made for T = Object, so its cast
        /// fits all of them. (Made for GameObject, every copy of a component failed with "Specified cast is not
        /// valid": e.g. TextMeshPro drop-down lists - the screen quality window's lists stayed on screen as "Option A"
        /// and could not be opened.)
        /// </summary>
        [HarmonyPatch]
        private static class GenericPatch
        {
            [HarmonyPostfix]
            private static void Postfix(Object original, Object __result) => Patches.Safe(original, __result);

            [HarmonyTargetMethods]
            private static IEnumerable<System.Reflection.MethodBase> Generic()
            {
                foreach (var m in typeof(Object).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (m.Name != nameof(Object.Instantiate) || !m.IsGenericMethodDefinition || m.GetParameters().Length != 1) continue;
                    System.Reflection.MethodBase g = null;
                    try { g = m.MakeGenericMethod(typeof(Object)); } catch { }
                    if (g != null) yield return g;
                }
            }
        }
    }

    /// <summary>On an effect of ours the others copied: when it goes, theirs goes.</summary>
    internal class EffectTracker : MonoBehaviour
    {
        public int Id;
        private void OnDestroy()
        {
            try { EffectSync.Gone(Id); } catch { }
        }
    }
}
