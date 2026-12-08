using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// What monsters and villagers look like, mirrored from the map's controller to everyone else in the map.
    /// The game rolls many looks at random when something spawns (a villager's clothes, face and colours; parts
    /// switched on/off) and fades things in/out, so a copy made on another machine can look different or even be
    /// invisible. Every 2 s the controller sends, per monster / villager: for every part (in hierarchy order) whether
    /// it is on, and its sprite, colour and visibility; the copies take exactly that.
    /// </summary>
    internal static class LookSync
    {
        private static float _nextSend, _nextFull, _nextDiag;
        private static readonly Dictionary<string, int> _sentHash = new Dictionary<string, int>();
        private static Dictionary<string, Sprite> _sprites;
        private static float _spritesBuiltAt = -100f;
        private static readonly HashSet<string> _mismatchLogged = new HashSet<string>();
        private static int _scene = -1;

        private static CoopSession S => CoopSession.Instance;
        private static bool Controller => MonsterSync.MapController != 0 && !MonsterSync.PuppetMode;

        // ------------------------------------------------------------------ capture / apply

        private static byte[] Capture(GameObject root)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            var parts = root.GetComponentsInChildren<Transform>(true);
            w.Write((ushort)parts.Length);
            foreach (var t in parts)
            {
                var sr = t.GetComponent<SpriteRenderer>();
                var sg = t.GetComponent<UnityEngine.Rendering.SortingGroup>();
                byte flags = (byte)((t.gameObject.activeSelf ? 1 : 0) | (sr != null ? 2 : 0) | (sr != null && sr.enabled ? 4 : 0) | (sg != null ? 8 : 0));
                w.Write(flags);
                var sc = t.localScale; w.Write(sc.x); w.Write(sc.y); w.Write(t.localPosition.z);
                if (sg != null) { w.Write(sg.sortingLayerID); w.Write(sg.sortingOrder); }
                if (sr == null) continue;
                w.Write(sr.sortingLayerID); w.Write(sr.sortingOrder);
                w.Write(sr.sprite != null ? sr.sprite.name : "");
                Color32 c = sr.color;
                w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
            }
            w.Flush();
            return ms.ToArray();
        }

        private static void Apply(GameObject root, byte[] blob, string what)
        {
            using var r = new BinaryReader(new MemoryStream(blob));
            int n = r.ReadUInt16();
            var parts = root.GetComponentsInChildren<Transform>(true);
            if (parts.Length != n)
            {
                if (_mismatchLogged.Add(what)) Plugin.Log.LogInfo($"Look of '{what}' can't be copied: {n} parts there, {parts.Length} here.");
                return;
            }
            for (int i = 0; i < n; i++)
            {
                byte flags = r.ReadByte();
                var t = parts[i];
                bool active = (flags & 1) != 0;
                if (i > 0 && t.gameObject.activeSelf != active) t.gameObject.SetActive(active); // the root is ours to show/hide
                float sx = r.ReadSingle(), sy = r.ReadSingle(), lz = r.ReadSingle();
                // Size only: which way it faces (the sign) is driven every frame by the pose sync, a 2 s old sign
                // would make it walk backwards. The root's place is driven by the position sync.
                var cur = t.localScale;
                if (i == 0)
                {
                    // The root: the controller's real size becomes the size the game turns it with.
                    var cs = t.GetComponent<CharacterSystem>();
                    if (cs != null && Mathf.Abs(sx) > 0.05f && Mathf.Abs(sy) > 0.05f) NpcPose.SetBaseSize(cs, sx, sy);
                }
                else
                    t.localScale = new Vector3((cur.x < 0 ? -1f : 1f) * Mathf.Abs(sx), (cur.y < 0 ? -1f : 1f) * Mathf.Abs(sy), cur.z);
                if (i > 0) { var lp = t.localPosition; t.localPosition = new Vector3(lp.x, lp.y, lz); }
                if ((flags & 8) != 0)
                {
                    int gl = r.ReadInt32(), go = r.ReadInt32();
                    var sg = t.GetComponent<UnityEngine.Rendering.SortingGroup>();
                    if (sg != null) { sg.sortingLayerID = gl; sg.sortingOrder = go; }
                }
                if ((flags & 2) == 0) continue;
                int sl = r.ReadInt32(), so = r.ReadInt32();
                string spriteName = r.ReadString();
                var c = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                var sr = t.GetComponent<SpriteRenderer>();
                if (sr == null) continue;
                sr.enabled = (flags & 4) != 0;
                sr.color = c;
                sr.sortingLayerID = sl; sr.sortingOrder = so;
                if ((sr.sprite != null ? sr.sprite.name : "") != spriteName)
                    sr.sprite = string.IsNullOrEmpty(spriteName) ? null : FindSprite(spriteName) ?? sr.sprite;
            }
        }

        private static Sprite FindSprite(string name)
        {
            if (_sprites == null || (!_sprites.ContainsKey(name) && Time.unscaledTime - _spritesBuiltAt > 10f))
            {
                _sprites = new Dictionary<string, Sprite>();
                foreach (var s in Resources.FindObjectsOfTypeAll<Sprite>())
                    if (s != null && !_sprites.ContainsKey(s.name)) _sprites[s.name] = s;
                _spritesBuiltAt = Time.unscaledTime;
            }
            return _sprites.TryGetValue(name, out var sp) ? sp : null;
        }

        // ------------------------------------------------------------------ tick (controller sends)

        internal static void Tick()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _scene) { _scene = scene.handle; _sentHash.Clear(); }
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            if (MonsterSync.PuppetMode) { Diagnose(); return; }
            if (!Controller || Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + 2f;
            bool full = Time.unscaledTime >= _nextFull; // everything every 10 s (for whoever just arrived)
            if (full) _nextFull = Time.unscaledTime + 10f;

            var monsters = new List<(int, byte[])>();
            var villagers = new List<(string, byte[])>();
            if (MonsterSync.Instance != null)
                foreach (var kv in MonsterSync.Instance.ControlledMonsters)
                {
                    var blob = Capture(kv.Value.gameObject);
                    if (Changed("m" + kv.Key, blob, full)) monsters.Add((kv.Key, blob));
                }
            if (VillagerSync.Instance != null)
                foreach (var kv in VillagerSync.Instance.ControlledVillagers)
                {
                    var blob = Capture(kv.Value.gameObject);
                    if (Changed("v" + kv.Key, blob, full)) villagers.Add((kv.Key, blob));
                }
            if (monsters.Count == 0 && villagers.Count == 0) return;

            using var w = Protocol.BeginOwned(MsgType.Looks, S.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write((ushort)monsters.Count);
            foreach (var (id, blob) in monsters) { w.Write(id); w.Write(blob.Length); w.Write(blob); }
            w.Write((ushort)villagers.Count);
            foreach (var (id, blob) in villagers) { w.Write(id); w.Write(blob.Length); w.Write(blob); }
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
        }

        private static bool Changed(string key, byte[] blob, bool full)
        {
            int h = 17;
            foreach (var b in blob) h = h * 31 + b;
            bool changed = !_sentHash.TryGetValue(key, out int was) || was != h;
            _sentHash[key] = h;
            return changed || full;
        }

        // ------------------------------------------------------------------ receive (everyone else)

        internal static void Receive(ulong owner, byte[] data)
        {
            if (!MonsterSync.PuppetMode || owner != MonsterSync.MapController) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                if (r.ReadString() != HomeMaps.Current || Santhai.IsLoadingScene) return;
                int nm = r.ReadUInt16();
                for (int i = 0; i < nm; i++)
                {
                    int id = r.ReadInt32(); var blob = r.ReadBytes(r.ReadInt32());
                    var npc = MonsterSync.Instance != null ? MonsterSync.Instance.PuppetNpc(id) : null;
                    if (npc != null) Apply(npc.gameObject, blob, npc.NPCKey);
                }
                int nv = r.ReadUInt16();
                for (int i = 0; i < nv; i++)
                {
                    string id = r.ReadString(); var blob = r.ReadBytes(r.ReadInt32());
                    var npc = VillagerSync.Instance != null ? VillagerSync.Instance.FollowedNpc(id) : null;
                    if (npc != null) Apply(npc.gameObject, blob, npc.NPCKey);
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Look sync: {e.Message}"); }
        }

        // ------------------------------------------------------------------ diagnostics

        /// <summary>Every 10 s: each copy we show, where it is and whether it can be seen (for bug reports).</summary>
        private static void Diagnose()
        {
            if (Time.unscaledTime < _nextDiag) return;
            _nextDiag = Time.unscaledTime + 10f;
            var me = Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.transform.position : Vector3.zero;
            var sb = new System.Text.StringBuilder("Copies here (kind @x,y dist, visible): ");
            int n = 0;
            void Add(NPCCharacter c)
            {
                if (c == null) return;
                var p = c.transform.position;
                sb.Append(c.NPCKey).Append(" @").Append(p.x.ToString("0")).Append(',').Append(p.y.ToString("0"))
                  .Append(' ').Append(Vector2.Distance(p, me).ToString("0")).Append("m ").Append(VisibleInfo(c.gameObject)).Append(" | ");
                n++;
            }
            if (MonsterSync.Instance != null) foreach (var c in MonsterSync.Instance.PuppetNpcs) Add(c);
            if (VillagerSync.Instance != null) foreach (var c in VillagerSync.Instance.FollowedNpcs) Add(c);
            if (n > 0) Plugin.Log.LogInfo(sb.ToString());
        }

        private static string VisibleInfo(GameObject go)
        {
            if (!go.activeInHierarchy) return "OFF";
            int on = 0, all = 0;
            foreach (var sr in go.GetComponentsInChildren<SpriteRenderer>())
            {
                all++;
                if (sr.enabled && sr.sprite != null && sr.color.a > 0.05f) on++;
            }
            var sg = go.GetComponent<UnityEngine.Rendering.SortingGroup>();
            string sort = sg != null ? $" sg={SortingLayer.IDToName(sg.sortingLayerID)}/{sg.sortingOrder}" : "";
            var s = go.transform.lossyScale;
            return (on == 0 ? $"INVISIBLE(0/{all})" : $"ok({on}/{all})") + $" z={go.transform.position.z:0.#} scale={s.x:0.##},{s.y:0.##}{sort}";
        }
    }
}
