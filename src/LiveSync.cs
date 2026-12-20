using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Everything a player's skills put into the world, live on everyone's screen, every frame (up to 60 a second):
    ///  - helpers a skill calls up (skeletons, soldiers, horse, ghosts, the double, minions, the stampede), the
    ///    Businessman's balloon;
    ///  - the skill objects themselves (rain ritual, turret, carts, bombs...), which move and change while they last;
    ///  - the effects our player makes (from <see cref="EffectSync"/>).
    /// The real one runs only on its owner's machine (thinks, moves by its physics, hits). The others get, per object:
    /// where it is, its turn and size, what its animation is doing, and its look as it changes: which parts are on,
    /// each picture and its colour, how bright and big each light is, which particles are spraying. Carts are solid
    /// on everyone's screen: stand on them, bump them; a push goes to the owner's cart.
    /// </summary>
    internal static class LiveSync
    {
        internal enum Kind : byte { Helper = 0, Skill = 1, Effect = 2 }

        private const float FrameInterval = 1f / 60f;
        private const float FullInterval = 1f;
        private const float StateRefresh = 0.25f;
        private const int MaxParts = 160;

        private static CoopSession S => CoopSession.Instance;

        // ================================================================== parts of an object

        private class LightRef { public Component C; public FieldInfo[] F; public PropertyInfo[] P; }

        private class Parts
        {
            public Transform Root;
            public Transform[] T;
            public string[] Paths;
            public SpriteRenderer[] Sr; public int[] SrAt;
            public LightRef[] L; public int[] LAt;
            public ParticleSystem[] Ps; public int[] PsAt;
            public LineRenderer[] Lr; public int[] LrAt;
            public int[] BdAt; // parts that move by their own physics (a cart's wheels)
            public float[] RestRot; public Vector2[] RestPos; public Vector2[] RestScale; // how each part sat when it was made
            public List<int> Moved = new List<int>(); // parts its code has turned / moved since (a turret's barrel)
            public Animator Anim;
            public int Count;
        }

        private static readonly Dictionary<System.Type, (FieldInfo[] f, PropertyInfo[] p)> _lightMembers = new Dictionary<System.Type, (FieldInfo[], PropertyInfo[])>();

        /// <summary>The values that make a light bright/big/coloured (each light kind names them its own way).</summary>
        private static (FieldInfo[] f, PropertyInfo[] p) LightMembers(System.Type t)
        {
            if (_lightMembers.TryGetValue(t, out var m)) return m;
            var fs = new List<FieldInfo>(); var ps = new List<PropertyInfo>();
            bool Wanted(string n, System.Type ty)
            {
                if (ty != typeof(float) && ty != typeof(Color)) return false;
                n = n.ToLowerInvariant();
                return n.Contains("color") || n.Contains("colour") || n.Contains("intens") || n == "size" || n.Contains("radius") || n.Contains("range") || n.Contains("alpha");
            }
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public))
                if (Wanted(f.Name, f.FieldType) && fs.Count < 4) fs.Add(f);
            if (fs.Count == 0)
                foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public))
                    if (p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && Wanted(p.Name, p.PropertyType) && ps.Count < 4) ps.Add(p);
            m = (fs.ToArray(), ps.ToArray());
            _lightMembers[t] = m;
            return m;
        }

        private static string PathOf(Transform t, Transform root)
        {
            if (t == root) return "";
            var sb = new System.Text.StringBuilder(t.name);
            for (var p = t.parent; p != null && p != root; p = p.parent) sb.Insert(0, p.name + "/");
            return sb.ToString();
        }

        private static Parts Build(GameObject go)
        {
            var root = go.transform;
            var all = root.GetComponentsInChildren<Transform>(true);
            int n = Mathf.Min(all.Length, MaxParts);
            var p = new Parts { Root = root, T = new Transform[n], Paths = new string[n], Count = all.Length };
            var sr = new List<SpriteRenderer>(); var srAt = new List<int>();
            var l = new List<LightRef>(); var lAt = new List<int>();
            var ps = new List<ParticleSystem>(); var psAt = new List<int>();
            var lr = new List<LineRenderer>(); var lrAt = new List<int>();
            var bdAt = new List<int>();
            for (int i = 0; i < n; i++)
            {
                var t = all[i];
                p.T[i] = t; p.Paths[i] = PathOf(t, root);
                var s = t.GetComponent<SpriteRenderer>(); if (s != null) { sr.Add(s); srAt.Add(i); }
                var q = t.GetComponent<ParticleSystem>(); if (q != null) { ps.Add(q); psAt.Add(i); }
                var ln = t.GetComponent<LineRenderer>(); if (ln != null) { lr.Add(ln); lrAt.Add(i); }
                if (i > 0 && bdAt.Count < 8 && t.GetComponent<Rigidbody2D>() != null) bdAt.Add(i);
                foreach (var mb in t.GetComponents<MonoBehaviour>())
                {
                    if (mb == null || !EffectSync.IsLight(mb.GetType())) continue;
                    var (f, pr) = LightMembers(mb.GetType());
                    l.Add(new LightRef { C = mb, F = f, P = pr }); lAt.Add(i);
                }
            }
            p.Sr = sr.ToArray(); p.SrAt = srAt.ToArray();
            p.L = l.ToArray(); p.LAt = lAt.ToArray();
            p.Ps = ps.ToArray(); p.PsAt = psAt.ToArray();
            p.Lr = lr.ToArray(); p.LrAt = lrAt.ToArray();
            p.BdAt = bdAt.ToArray();
            p.RestRot = new float[n]; p.RestPos = new Vector2[n]; p.RestScale = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                p.RestRot[i] = p.T[i] != null ? p.T[i].localEulerAngles.z : 0f;
                p.RestPos[i] = p.T[i] != null ? (Vector2)p.T[i].localPosition : Vector2.zero;
                p.RestScale[i] = p.T[i] != null ? (Vector2)p.T[i].localScale : Vector2.one;
            }
            p.Anim = go.GetComponentInChildren<Animator>();
            return p;
        }

        /// <summary>How it looks right now (parts on/off, pictures on and their colours, lights, particles).</summary>
        private static void WriteState(BinaryWriter w, Parts p)
        {
            int n = p.T.Length;
            byte bits = 0; int k = 0;
            for (int i = 0; i < n; i++)
            {
                if (p.T[i] != null && p.T[i].gameObject.activeSelf) bits |= (byte)(1 << k);
                if (++k == 8) { w.Write(bits); bits = 0; k = 0; }
            }
            if (k > 0) w.Write(bits);
            foreach (var s in p.Sr)
            {
                if (s == null) { w.Write((byte)0); w.Write(0); continue; }
                w.Write((byte)((s.enabled ? 1 : 0) | (s.flipX ? 2 : 0) | (s.flipY ? 4 : 0)));
                Color32 c = s.color; w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
            }
            foreach (var l in p.L)
            {
                var b = l.C as Behaviour;
                w.Write((byte)(b != null && b.enabled ? 1 : 0));
                w.Write((byte)(l.F.Length + l.P.Length));
                foreach (var f in l.F) WriteValue(w, b != null ? f.GetValue(b) : null, f.FieldType);
                foreach (var pr in l.P) { object v = null; try { if (b != null) v = pr.GetValue(b); } catch { } WriteValue(w, v, pr.PropertyType); }
            }
            bits = 0; k = 0;
            foreach (var q in p.Ps)
            {
                if (q != null && q.isEmitting) bits |= (byte)(1 << k);
                if (++k == 8) { w.Write(bits); bits = 0; k = 0; }
            }
            if (k > 0) w.Write(bits);
            // lines drawn by code (ropes, beams): their points
            w.Write((byte)p.Lr.Length);
            foreach (var l in p.Lr)
            {
                int n2 = l != null ? Mathf.Min(l.positionCount, 32) : 0;
                w.Write((byte)(l != null && l.enabled ? 1 : 0)); w.Write((byte)n2);
                for (int i = 0; i < n2; i++) { var v = l.GetPosition(i); w.Write(v.x); w.Write(v.y); w.Write(v.z); }
            }
            // parts its code turned or moved (a turret's barrel aiming): their own turn and place
            for (int i = 1; i < p.T.Length && p.Moved.Count < 16; i++)
            {
                var t = p.T[i];
                if (t == null || p.Moved.Contains(i) || System.Array.IndexOf(p.BdAt, i) >= 0) continue;
                if (Mathf.Abs(Mathf.DeltaAngle(t.localEulerAngles.z, p.RestRot[i])) > 1f || ((Vector2)t.localPosition - p.RestPos[i]).sqrMagnitude > 1e-4f ||
                    ((Vector2)t.localScale - p.RestScale[i]).sqrMagnitude > 1e-4f) p.Moved.Add(i);
            }
            w.Write((byte)p.Moved.Count);
            foreach (var i in p.Moved)
            {
                var t = p.T[i];
                w.Write((ushort)i);
                var lp = t != null ? t.localPosition : Vector3.zero;
                w.Write(lp.x); w.Write(lp.y); w.Write(t != null ? t.localEulerAngles.z : 0f);
                var ls = t != null ? t.localScale : Vector3.one; // a barrel flipped to aim the other way
                w.Write(ls.x); w.Write(ls.y);
            }
            // parts turning / moving by their own physics (wheels)
            w.Write((byte)p.BdAt.Length);
            foreach (var at in p.BdAt)
            {
                var t = p.T[at];
                var lp = t != null ? t.localPosition : Vector3.zero;
                w.Write(lp.x); w.Write(lp.y); w.Write(t != null ? t.localEulerAngles.z : 0f);
            }
            // the animation's own values (walking speed, flags): many moves are driven by these, not by the pose
            var a = p.Anim;
            if (a == null || !a.isActiveAndEnabled || a.runtimeAnimatorController == null) { w.Write((byte)0); return; }
            var prm = a.parameters;
            int np = Mathf.Min(prm.Length, 24);
            w.Write((byte)np);
            for (int i = 0; i < np; i++)
            {
                var x = prm[i];
                w.Write(x.nameHash);
                switch (x.type)
                {
                    case AnimatorControllerParameterType.Float: w.Write((byte)0); w.Write(a.GetFloat(x.nameHash)); break;
                    case AnimatorControllerParameterType.Int: w.Write((byte)1); w.Write((float)a.GetInteger(x.nameHash)); break;
                    case AnimatorControllerParameterType.Bool: w.Write((byte)2); w.Write(a.GetBool(x.nameHash) ? 1f : 0f); break;
                    default: w.Write((byte)3); w.Write(0f); break; // triggers: fired by the pose itself
                }
            }
        }

        /// <summary>Every light value as 16 bytes (a number in the first 4), so one we don't have can be skipped.</summary>
        private static void WriteValue(BinaryWriter w, object v, System.Type t)
        {
            Color c = t == typeof(float) ? new Color(v is float f ? f : 0f, 0f, 0f, 0f) : (v is Color cc ? cc : Color.clear);
            w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
        }

        private static object ReadValue(BinaryReader r, System.Type t)
        {
            var c = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            return t == typeof(float) ? (object)c.r : c;
        }

        // ================================================================== ours

        private class Ours
        {
            public Kind Kind; public int Id; public GameObject Go; public string Name;
            public bool Local, Body;
            public Parts P; public int Version;
            public int StateHash; public float StateAt;
            public string SpriteSig; public float FullAt;
            public Vector3 LastPos; public float LastRot; public Vector3 LastScale; public int LastHash; public float LastTime = -1f;
        }

        private static readonly List<Ours> _ours = new List<Ours>();
        private static int _nextId = 1;
        private static float _nextFrame;
        private static bool _sentEmpty = true;
        private static readonly MemoryStream _buf = new MemoryStream();

        /// <summary>Our objects (also for a moment after they go: their goodbye effects).</summary>
        private static readonly Dictionary<int, float> _ourRoots = new Dictionary<int, float>();
        /// <summary>Set while code of one of our helpers / skill objects runs: what it makes is ours to show.</summary>
        internal static int Running;
        /// <summary>Set while something not ours dies (a monster our helper killed): its corpse/effects are not ours to send.</summary>
        internal static int Suppress;
        internal static bool IsOurs(GameObject go) => go != null && _ourRoots.Count > 0 && _ourRoots.ContainsKey(go.transform.root.gameObject.GetInstanceID());

        private static Active Can => CoopFlow.InSharedWorld && !Santhai.IsLoadingScene && S != null ? Active.Yes : Active.No;
        private enum Active { No, Yes }

        private static void Track(GameObject go, Kind kind, string name, int id = 0, bool local = false)
        {
            if (go == null || Can == Active.No) return;
            if (_ours.Exists(o => o.Go == go)) return;
            var o = new Ours { Kind = kind, Id = id != 0 ? id : _nextId++, Go = go, Name = name, Local = local };
            o.Body = kind == Kind.Skill && IsBody(go);
            PatchScriptsOf(go); // (effects too: a missile's own code makes its explosion)
            o.P = Build(go);
            _ours.Add(o);
            _ourRoots[go.transform.root.gameObject.GetInstanceID()] = float.MaxValue;
            SendFull(o);
        }

        /// <summary>A cart (it rolls by its physics): solid on everyone's screen.</summary>
        private static bool IsBody(GameObject go)
        {
            var rb = go.GetComponent<Rigidbody2D>();
            return rb != null && rb.bodyType == RigidbodyType2D.Dynamic && (go.GetComponent<TankSkill>() != null || go.GetComponent<CartSkill>() != null);
        }

        internal static void TrackHelper(GameObject go, string name) => Track(go, Kind.Helper, name);
        internal static void TrackSkill(GameObject go, string skillKey, bool onBody = false)
        {
            Track(go, Kind.Skill, skillKey, 0, onBody);
            Plugin.Log.LogInfo($"Skill {skillKey}: live on the others' screens{(onBody ? " (on our figure)" : "")}.");
        }
        internal static void TrackEffect(GameObject go, int effectId, bool onPlayer) => Track(go, Kind.Effect, "", effectId, onPlayer);

        private static string SpriteSig(Parts p)
        {
            unchecked
            {
                int h = 17;
                foreach (var s in p.Sr) h = h * 31 + (s != null && s.sprite != null ? s.sprite.GetInstanceID() : 0);
                return h.ToString();
            }
        }

        /// <summary>Reliable: what it is and how its parts are named (so the others can match them), and its whole look.</summary>
        private static void SendFull(Ours o)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0 || o.Go == null) return;
            o.FullAt = Time.unscaledTime;
            o.SpriteSig = SpriteSig(o.P);
            using var w = Protocol.BeginOwned(MsgType.SummonLook, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write((byte)o.Kind); w.Write(o.Id); w.Write(o.Name ?? ""); w.Write(o.Version); w.Write(o.Local); w.Write(o.Body);
            var p = o.P;
            w.Write((ushort)p.T.Length);
            foreach (var path in p.Paths) w.Write(path);
            w.Write((ushort)p.Sr.Length);
            for (int i = 0; i < p.Sr.Length; i++)
            {
                w.Write((ushort)p.SrAt[i]);
                var sr = p.Sr[i];
                w.Write(sr != null ? EffectSync.SpriteKey(sr.sprite) : "");
                w.Write(sr != null ? sr.sortingOrder : 0);
            }
            w.Write((ushort)p.L.Length);
            for (int i = 0; i < p.L.Length; i++)
            {
                w.Write((ushort)p.LAt[i]);
                w.Write(p.L[i].C != null ? p.L[i].C.GetType().Name : "");
            }
            w.Write((ushort)p.Ps.Length);
            foreach (var at in p.PsAt) w.Write((ushort)at);
            w.Write((ushort)p.Lr.Length);
            foreach (var at in p.LrAt) w.Write((ushort)at);
            w.Write((byte)p.BdAt.Length);
            foreach (var at in p.BdAt) w.Write((ushort)at);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static bool Gone(Ours o) => o.Go == null || (o.Kind != Kind.Effect && !o.Go.activeInHierarchy);

        private static void Stream()
        {
            // forget what is gone (its root stays "ours" a moment longer for its goodbye effects)
            for (int i = _ours.Count - 1; i >= 0; i--)
            {
                var o = _ours[i];
                if (!Gone(o)) continue;
                if (o.Go != null) _ourRoots[o.Go.transform.root.gameObject.GetInstanceID()] = Time.unscaledTime + 3f;
                _ours.RemoveAt(i);
                SendGone(o);
            }
            if (_ourRoots.Count > _ours.Count)
            {
                List<int> old = null;
                foreach (var kv in _ourRoots) if (kv.Value < Time.unscaledTime) (old ??= new List<int>()).Add(kv.Key);
                if (old != null) foreach (var k in old) _ourRoots.Remove(k);
            }
            var s = S;
            if (s == null || s.Peers.Count == 0 || Can == Active.No) return;
            if (Time.unscaledTime < _nextFrame) return;
            _nextFrame = Time.unscaledTime + FrameInterval;
            if (_ours.Count == 0 && _sentEmpty) return;

            using var w = Protocol.BeginOwned(MsgType.SummonState, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            // Many at once (a rain of effects): take turns, a packet stays small. Nothing is dropped by being left out.
            int count = Mathf.Min(_ours.Count, 40);
            w.Write((byte)count);
            if (_turn >= _ours.Count) _turn = 0;
            for (int j = 0; j < count; j++)
            {
                var o = _ours[(_turn + j) % _ours.Count];
                var t = o.Go.transform;
                // parts added / removed while it lives (a weapon, a light): name them again
                int childCount = t.GetComponentsInChildren<Transform>(true).Length;
                if (childCount != o.P.Count) { o.P = Build(o.Go); o.Version++; SendFull(o); }
                else if (Time.unscaledTime - o.FullAt > FullInterval || SpriteSig(o.P) != o.SpriteSig) SendFull(o);

                w.Write((byte)o.Kind); w.Write(o.Id); w.Write(o.Version);
                Vector3 pos = o.Local ? t.localPosition : t.position;
                float rz = o.Local ? t.localEulerAngles.z : t.eulerAngles.z;
                Vector3 sc = o.Local ? t.localScale : t.lossyScale;
                int hash = 0; float time = 0f;
                var anim = o.P.Anim;
                if (anim != null && anim.isActiveAndEnabled && anim.layerCount > 0)
                {
                    var st = anim.GetCurrentAnimatorStateInfo(0);
                    hash = st.fullPathHash; time = st.normalizedTime;
                }
                _buf.SetLength(0);
                using (var sw = new BinaryWriter(_buf, System.Text.Encoding.UTF8, leaveOpen: true)) WriteState(sw, o.P);
                var bytes = _buf.ToArray();
                int h = Hash(bytes);
                bool refresh = Time.unscaledTime - o.StateAt > StateRefresh;
                bool sendState = h != o.StateHash || refresh;
                bool moved = refresh || (pos - o.LastPos).sqrMagnitude > 1e-6f || Mathf.Abs(Mathf.DeltaAngle(rz, o.LastRot)) > 0.05f ||
                             (sc - o.LastScale).sqrMagnitude > 1e-6f || hash != o.LastHash || Mathf.Abs(time - o.LastTime) > 1e-4f;
                if (!moved && !sendState) { w.Write((byte)0); continue; } // still there, nothing changed
                w.Write((byte)1);
                o.LastPos = pos; o.LastRot = rz; o.LastScale = sc; o.LastHash = hash; o.LastTime = time;
                w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); w.Write(rz); w.Write(sc.x); w.Write(sc.y);
                w.Write(hash); w.Write(time);
                if (sendState)
                {
                    o.StateHash = h; o.StateAt = Time.unscaledTime;
                    w.Write((ushort)bytes.Length); w.Write(bytes);
                }
                else w.Write((ushort)0);
            }
            _turn += count;
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
            _sentEmpty = count == 0;
        }

        private static int _turn;

        private static void SendGone(Ours o)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.LiveGone, s.Me.m_SteamID, out var ms);
            w.Write((byte)o.Kind); w.Write(o.Id);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveGone(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                var kind = (Kind)r.ReadByte(); int id = r.ReadInt32();
                if (_theirs.TryGetValue(owner, out var th)) Remove(th, (kind, id));
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Live object gone: {e.Message}"); }
        }

        private static int Hash(byte[] b) { unchecked { int h = 17; foreach (var x in b) h = h * 31 + x; return h; } }

        // ================================================================== theirs

        private class Copy
        {
            public Kind Kind; public int Id; public string Name; public int Version = -1;
            public GameObject Go; public bool Local, Body, Made;
            public Transform[] T; public SpriteRenderer[] Sr; public LightRef[] L; public string[] LType; public ParticleSystem[] Ps; public LineRenderer[] Lr; public Transform[] Bd;
            public int Children; public float NextCheck;
            public Animator Anim; public int Hash;
            public Vector3 To; public float Rot; public Vector2 Scale; public bool Placed;
            public Rigidbody2D Rb;
        }

        private class Theirs
        {
            public float Heard;
            /// <summary>Their map not ours until now / when it became ours with us already there (their helpers come in with a puff).</summary>
            public bool Away; public float Back = -10f;
            public readonly Dictionary<(Kind, int), Copy> Copies = new Dictionary<(Kind, int), Copy>();
        }
        private static readonly Dictionary<ulong, Theirs> _theirs = new Dictionary<ulong, Theirs>();
        private static readonly HashSet<string> _unknown = new HashSet<string>();

        private static Theirs Of(ulong owner)
        {
            if (!_theirs.TryGetValue(owner, out var th)) _theirs[owner] = th = new Theirs();
            return th;
        }

        private static bool Here(string map) => CoopFlow.InSharedWorld && !Santhai.IsLoadingScene && map == HomeMaps.Current;

        /// <summary>What it is and how its parts are named: make (or re-match) our copy.</summary>
        internal static void ReceiveFull(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string map = r.ReadString();
                var kind = (Kind)r.ReadByte(); int id = r.ReadInt32(); string name = r.ReadString(); int version = r.ReadInt32();
                bool local = r.ReadBoolean(), body = r.ReadBoolean();
                int nt = r.ReadUInt16(); var paths = new string[nt]; for (int i = 0; i < nt; i++) paths[i] = r.ReadString();
                int ns = r.ReadUInt16(); var srAt = new int[ns]; var sprites = new string[ns]; var orders = new int[ns];
                for (int i = 0; i < ns; i++) { srAt[i] = r.ReadUInt16(); sprites[i] = r.ReadString(); orders[i] = r.ReadInt32(); }
                int nl = r.ReadUInt16(); var lAt = new int[nl]; var lType = new string[nl];
                for (int i = 0; i < nl; i++) { lAt[i] = r.ReadUInt16(); lType[i] = r.ReadString(); }
                int np = r.ReadUInt16(); var psAt = new int[np]; for (int i = 0; i < np; i++) psAt[i] = r.ReadUInt16();
                int nlr = r.ReadUInt16(); var lrAt = new int[nlr]; for (int i = 0; i < nlr; i++) lrAt[i] = r.ReadUInt16();
                int nbd = r.ReadByte(); var bdAt = new int[nbd]; for (int i = 0; i < nbd; i++) bdAt[i] = r.ReadUInt16();
                if (!Here(map)) return;

                var th = Of(owner);
                th.Heard = Time.unscaledTime;
                if (!th.Copies.TryGetValue((kind, id), out var c)) th.Copies[(kind, id)] = c = new Copy { Kind = kind, Id = id, Name = name, Local = local, Body = body };
                if (kind == Kind.Effect) EffectSync.KeepLive(owner, id);
                if (c.Go == null && !c.Made)
                {
                    c.Go = Make(owner, c);
                    c.Made = c.Go != null || kind != Kind.Effect; // an effect's copy may come a moment later
                    if (c.Go == null) return;
                }
                if (c.Go == null) return;

                // match the parts by name
                var byPath = new Dictionary<string, Transform>();
                foreach (var t in c.Go.GetComponentsInChildren<Transform>(true)) { string p = PathOf(t, c.Go.transform); if (!byPath.ContainsKey(p)) byPath[p] = t; }
                c.T = new Transform[nt];
                for (int i = 0; i < nt; i++) byPath.TryGetValue(paths[i], out c.T[i]);
                c.Sr = new SpriteRenderer[ns];
                for (int i = 0; i < ns; i++)
                {
                    var t = c.T[srAt[i]];
                    var sr = t != null ? t.GetComponent<SpriteRenderer>() : null;
                    c.Sr[i] = sr;
                    if (sr == null) continue;
                    sr.sortingOrder = orders[i];
                    if (!EffectSync.SameSprite(sr.sprite, sprites[i]))
                        sr.sprite = string.IsNullOrEmpty(sprites[i]) ? null : EffectSync.FindSprite(sprites[i]) ?? sr.sprite;
                }
                c.L = new LightRef[nl]; c.LType = lType;
                for (int i = 0; i < nl; i++)
                {
                    var t = c.T[lAt[i]];
                    if (t == null) continue;
                    foreach (var mb in t.GetComponents<MonoBehaviour>())
                        if (mb != null && mb.GetType().Name == lType[i]) { var (f, p) = LightMembers(mb.GetType()); c.L[i] = new LightRef { C = mb, F = f, P = p }; break; }
                }
                c.Ps = new ParticleSystem[np];
                for (int i = 0; i < np; i++) { var t = c.T[psAt[i]]; c.Ps[i] = t != null ? t.GetComponent<ParticleSystem>() : null; }
                c.Bd = new Transform[nbd];
                for (int i = 0; i < nbd; i++) c.Bd[i] = c.T[bdAt[i]];
                c.Lr = new LineRenderer[nlr];
                for (int i = 0; i < nlr; i++) { var t = c.T[lrAt[i]]; c.Lr[i] = t != null ? t.GetComponent<LineRenderer>() : null; }
                c.Anim = c.Go.GetComponentInChildren<Animator>();
                c.Version = version;
                c.Children = c.Go.GetComponentsInChildren<Transform>(true).Length;
                if (c.Kind != Kind.Effect) HideUnknown(c);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Live object: {e.Message}"); }
        }

        /// <summary>Every frame: where each is and how it looks now.</summary>
        internal static void ReceiveState(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string map = r.ReadString();
                int n = r.ReadByte();
                var th = Of(owner);
                th.Heard = Time.unscaledTime;
                if (!Here(map)) { Clear(th, PlayerSync.Calm && !Santhai.IsLoadingScene); th.Away = true; return; }
                if (th.Away) { th.Away = false; if (PlayerSync.Calm) th.Back = Time.unscaledTime; }
                for (int i = 0; i < n; i++)
                {
                    var kind = (Kind)r.ReadByte(); int id = r.ReadInt32(); int version = r.ReadInt32();
                    bool changed = r.ReadByte() != 0;
                    if (!changed) continue;
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    float rz = r.ReadSingle(); var sc = new Vector2(r.ReadSingle(), r.ReadSingle());
                    int hash = r.ReadInt32(); float time = r.ReadSingle();
                    int len = r.ReadUInt16(); var state = len > 0 ? r.ReadBytes(len) : null;
                    if (!th.Copies.TryGetValue((kind, id), out var c)) continue; // its full description comes first
                    if (c.Kind == Kind.Effect && c.Go == null) c.Go = EffectSync.CopyOf(owner, id); // made by the effect message
                    if (c.Go == null) continue;
                    c.To = pos; c.Rot = rz; c.Scale = sc;
                    if (!c.Placed)
                    {
                        c.Placed = true; Place(c, 1f);
                        // came into our map with them (not one they called / let go here)
                        if (c.Kind == Kind.Helper && Time.unscaledTime - th.Back < 3f && c.Go.activeInHierarchy) PlayerSync.Puff(c.Go.transform.position);
                    }
                    if (c.Anim != null && hash != 0 && hash != c.Hash && c.Anim.isActiveAndEnabled && c.Anim.HasState(0, hash))
                    {
                        c.Hash = hash;
                        c.Anim.Play(hash, 0, time - Mathf.Floor(time));
                    }
                    if (state != null && version == c.Version && c.T != null) ApplyState(c, state);
                }
                // (what's gone comes in its own message: a packet lists only some of them in turn)
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Live object state: {e.Message}"); }
        }

        private static void ApplyState(Copy c, byte[] state)
        {
            using var r = new BinaryReader(new MemoryStream(state));
            int n = c.T.Length;
            for (int i = 0; i < n; i += 8)
            {
                byte bits = r.ReadByte();
                for (int k = 0; k < 8 && i + k < n; k++)
                {
                    var t = c.T[i + k];
                    bool on = (bits & (1 << k)) != 0;
                    if (t != null && t != c.Go.transform && t.gameObject.activeSelf != on) t.gameObject.SetActive(on);
                }
            }
            foreach (var sr in c.Sr)
            {
                byte fl = r.ReadByte(); var col = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                if (sr == null) continue;
                sr.enabled = (fl & 1) != 0; sr.color = col; sr.flipX = (fl & 2) != 0; sr.flipY = (fl & 4) != 0;
            }
            for (int i = 0; i < c.L.Length; i++)
            {
                var l = c.L[i];
                bool on = r.ReadByte() != 0;
                int nv = r.ReadByte();
                if (l == null || l.F.Length + l.P.Length != nv) { r.BaseStream.Position += 16 * nv; continue; } // a light we don't have here
                var b = l.C as Behaviour;
                if (b != null && b.enabled != on) b.enabled = on;
                foreach (var f in l.F) { var v = ReadValue(r, f.FieldType); if (b != null) f.SetValue(b, v); }
                foreach (var p in l.P) { var v = ReadValue(r, p.PropertyType); try { if (b != null) p.SetValue(b, v); } catch { } }
            }
            int np = c.Ps.Length;
            for (int i = 0; i < np; i += 8)
            {
                byte bits = r.ReadByte();
                for (int k = 0; k < 8 && i + k < np; k++)
                {
                    var q = c.Ps[i + k];
                    if (q == null) continue;
                    bool on = (bits & (1 << k)) != 0;
                    if (on && !q.isEmitting) q.Play(false);
                    else if (!on && q.isEmitting) q.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                }
            }
            if (r.BaseStream.Position >= r.BaseStream.Length) return;
            int nl2 = r.ReadByte();
            for (int i = 0; i < nl2; i++)
            {
                bool on = r.ReadByte() != 0; int n2 = r.ReadByte();
                var l = c.Lr != null && i < c.Lr.Length ? c.Lr[i] : null;
                if (l != null) { l.enabled = on; l.positionCount = n2; }
                for (int k = 0; k < n2; k++)
                {
                    var v = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    if (l != null) l.SetPosition(k, v);
                }
            }
            if (r.BaseStream.Position >= r.BaseStream.Length) return;
            int nm = r.ReadByte();
            for (int i = 0; i < nm; i++)
            {
                int at = r.ReadUInt16(); float x = r.ReadSingle(), y = r.ReadSingle(), rz = r.ReadSingle();
                float sx = r.ReadSingle(), sy = r.ReadSingle();
                var t = at < c.T.Length ? c.T[at] : null;
                if (t == null || t == c.Go.transform) continue;
                t.localPosition = new Vector3(x, y, t.localPosition.z);
                t.localRotation = Quaternion.Euler(0f, 0f, rz);
                if (Mathf.Abs(sx) > 1e-4f && Mathf.Abs(sy) > 1e-4f) t.localScale = new Vector3(sx, sy, t.localScale.z);
            }
            int nb = r.ReadByte();
            for (int i = 0; i < nb; i++)
            {
                float x = r.ReadSingle(), y = r.ReadSingle(), rz = r.ReadSingle();
                var t = c.Bd != null && i < c.Bd.Length ? c.Bd[i] : null;
                if (t == null) continue;
                t.localPosition = new Vector3(x, y, t.localPosition.z);
                t.localRotation = Quaternion.Euler(0f, 0f, rz);
            }
            if (r.BaseStream.Position >= r.BaseStream.Length) return;
            int npar = r.ReadByte();
            var anim = c.Anim;
            for (int i = 0; i < npar; i++)
            {
                int h = r.ReadInt32(); byte ty = r.ReadByte(); float v = r.ReadSingle();
                if (anim == null || !anim.isActiveAndEnabled) continue;
                try
                {
                    if (ty == 0) anim.SetFloat(h, v);
                    else if (ty == 1) anim.SetInteger(h, (int)v);
                    else if (ty == 2) anim.SetBool(h, v > 0.5f);
                }
                catch { }
            }
        }

        /// <summary>Parts the owner's one doesn't have (taken off by its game code, a marker something here put on it): not shown.</summary>
        private static void HideUnknown(Copy c)
        {
            if (c.T == null || c.Go == null) return;
            var have = new HashSet<Transform>(c.T);
            foreach (var t in c.Go.GetComponentsInChildren<Transform>(true))
            {
                if (t == c.Go.transform || have.Contains(t) || !t.gameObject.activeSelf) continue;
                bool topUnknown = t.parent == c.Go.transform || have.Contains(t.parent);
                if (topUnknown) t.gameObject.SetActive(false);
            }
            c.Children = c.Go.GetComponentsInChildren<Transform>(true).Length;
        }

        private static GameObject Make(ulong owner, Copy c)
        {
            if (c.Kind == Kind.Effect) return EffectSync.CopyOf(owner, c.Id);
            GameObject src;
            if (c.Kind == Kind.Skill)
            {
                SkillData data = null;
                try { data = Santhai.gameData != null && Santhai.gameData.Skills != null ? Santhai.gameData.Skills.GetSkillData(c.Name) : null; } catch { }
                src = data != null ? data.SkillObj : EffectSync.FindPrefab(c.Name, -1);
            }
            else
            {
                // "name|KIND": a pet / follower, loaded by its kind if this machine never had one
                string name = c.Name, kind = null;
                var bits = name.Split('|');
                if (bits.Length > 1) { kind = bits[1]; name = bits[0]; }
                src = EffectSync.FindPrefab(name, -1);
                if (src == null && !string.IsNullOrEmpty(kind) && Santhai.npcManger != null)
                {
                    var npc = Santhai.npcManger.FindNPCObjectResourceByKey(kind);
                    if (npc != null) src = npc.gameObject;
                }
            }
            if (src == null)
            {
                if (_unknown.Add(c.Name)) Plugin.Log.LogInfo($"A friend's '{c.Name}': not known here, not shown.");
                return null;
            }
            if (c.Kind == Kind.Helper && c.Name != null && c.Name.IndexOf('|') > 0)
            {
                var kb = c.Name.Split('|');
                if (kb.Length > 1 && SpouseShare.Hides(kb[1], owner)) return null; // one Chef J / Chin in the world: only its holder's
            }
            Transform parent = null;
            if (c.Local)
            {
                // on the caster's figure here
                var av = PlayerSync.Instance != null ? PlayerSync.Instance.AvatarRoot(owner) : null;
                if (av == null) return null;
                parent = av.transform;
            }
            GameObject go;
            if (c.Body) go = MakeBody(src);
            else if (c.Kind == Kind.Helper && src.GetComponent<CharacterSystem>() != null) go = MakeTarget(src, owner, c.Id, follower: c.Name != null && c.Name.IndexOf('|') > 0);
            else go = EffectSync.MakeCopy(src, Vector3.zero, Quaternion.identity, src.transform.lossyScale, parent, 0u, local: parent != null);
            if (go == null) return null;
            go.name = "SanthaiCoop.Live " + c.Name;
            foreach (var a in go.GetComponentsInChildren<Animator>(true)) { a.fireEvents = false; a.enabled = true; }
            if (!c.Body && go.GetComponent<LiveTarget>() == null) foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.tag = "Untagged";
            c.Rb = go.GetComponent<Rigidbody2D>();
            // someone's pet / follower ("name|KIND"): whose it is above its head, a person's hair in their colour
            if (c.Kind == Kind.Helper && c.Name != null && c.Name.IndexOf('|') > 0)
            {
                var ot = OwnerTag.Put(go, owner);
                var bits = c.Name.Split('|');
                if (ot != null && bits.Length > 2) ot.Uid = bits[2];
                if (bits.Length > 2) StaySync.NowFollowing(owner, bits[1], bits[2], go);
            }
            if (c.Body)
            {
                var relay = go.AddComponent<PushRelay>();
                relay.Owner = owner; relay.Id = c.Id;
            }
            if (c.Kind == Kind.Skill)
            {
                // its start sound, like the caster heard it
                var sb = src.GetComponent<SkillBase>();
                if (sb != null && sb.SoundStartUsing != null && sb.SoundStartUsing.Length > 0)
                {
                    var clip = sb.SoundStartUsing[Random.Range(0, sb.SoundStartUsing.Length)];
                    if (clip != null) Santhai.Play3DSound(clip, go.transform.position, Santhai.SFXVolume * sb.SoundUsingMult);
                }
            }
            return go;
        }

        /// <summary>
        /// A helper here: its game code switched off (it doesn't think or fight here), but it is still there for the
        /// monsters of this map to go after; what they do to it goes to its owner.
        /// </summary>
        private static GameObject MakeTarget(GameObject src, ulong owner, int id, bool follower = false)
        {
            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false);
            try
            {
                var go = Object.Instantiate(src, staging.transform, false);
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var t = mb.GetType();
                    bool unity = t.Namespace != null && t.Namespace.StartsWith("UnityEngine");
                    if (!unity && !EffectSync.IsLight(t)) mb.enabled = false;
                }
                // someone's pet / follower: can be "touched" (it only says whose it is: see LiveTargetPatches)
                if (follower) foreach (var it in go.GetComponentsInChildren<InteractiveTrigger>(true)) it.enabled = true;
                foreach (var j in go.GetComponentsInChildren<Joint2D>(true)) Object.DestroyImmediate(j);
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true)) { rb.bodyType = RigidbodyType2D.Kinematic; rb.velocity = Vector2.zero; }
                var cs = go.GetComponent<CharacterSystem>();
                if (cs != null) cs.IsAlive = true;
                // never into anyone's save (the game's save reads every NPC here; this one never started: it broke saving)
                var asNpc = go.GetComponent<NPCCharacter>();
                if (asNpc != null) { asNpc.CanSaveData = false; if (follower) StaySync.MarkNotOurs(asNpc, owner); }
                var tag = go.AddComponent<LiveTarget>();
                tag.Owner = owner; tag.Id = id;
                go.transform.SetParent(null, false);
                SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
                go.SetActive(true);
                return go;
            }
            finally { Object.Destroy(staging); }
        }

        /// <summary>A monster here hit a helper of theirs: the owner's real one takes it.</summary>
        internal static void SendHit(LiveTarget t, DamagePackage dm)
        {
            var s = S;
            if (s == null || t == null || dm == null) return;
            using var w = Protocol.BeginOwned(MsgType.LiveHit, s.Me.m_SteamID, out var ms);
            w.Write(t.Owner); w.Write(t.Id); w.Write(dm.Damage); w.Write(dm.PureDamage); w.Write(dm.LevelDamage);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceiveHit(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                ulong owner = r.ReadUInt64(); int id = r.ReadInt32(); float dmg = r.ReadSingle(); bool pure = r.ReadBoolean(); int lvl = r.ReadInt32();
                if (S == null || owner != S.Me.m_SteamID) return;
                var o = _ours.Find(x => x.Kind == Kind.Helper && x.Id == id);
                var cs = o != null && o.Go != null ? o.Go.GetComponent<CharacterSystem>() : null;
                if (cs == null || !cs.IsAlive) return;
                cs.ApplyDamage(new DamagePackage { Damage = dmg, MinimumDamage = 0f, PureDamage = pure, LevelDamage = lvl, ActionAfterHit = true, Team = -1 });
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Helper hit: {e.Message}"); }
        }

        /// <summary>A cart: no game code, but solid (stand on it, bump into it); moved by the owner's positions.</summary>
        private static GameObject MakeBody(GameObject src)
        {
            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false);
            try
            {
                var go = Object.Instantiate(src, staging.transform, false);
                foreach (var j in go.GetComponentsInChildren<Joint2D>(true)) Object.DestroyImmediate(j);
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true))
                    if (rb.gameObject != go) Object.DestroyImmediate(rb);
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var t = mb.GetType();
                    bool unity = t.Namespace != null && t.Namespace.StartsWith("UnityEngine");
                    if (!unity && !EffectSync.IsLight(t)) Object.DestroyImmediate(mb);
                }
                int solid = 0;
                foreach (var col in go.GetComponentsInChildren<Collider2D>(true))
                {
                    if (col.isTrigger) { col.enabled = false; continue; }
                    col.gameObject.layer = 8; // ground: players stand on it and bump into it
                    col.enabled = true; solid++;
                }
                Plugin.Log.LogInfo($"Cart '{src.name}': {solid} solid part(s) on our screen.");
                var body = go.GetComponent<Rigidbody2D>() ?? go.AddComponent<Rigidbody2D>();
                body.bodyType = RigidbodyType2D.Kinematic;
                body.useFullKinematicContacts = true;
                body.interpolation = RigidbodyInterpolation2D.Interpolate;
                go.transform.SetParent(null, false);
                SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
                go.SetActive(true);
                return go;
            }
            finally { Object.Destroy(staging); }
        }

        private static void Remove(Theirs th, (Kind, int) key)
        {
            // someone's pet / person stops following them: the one they left standing shows at once (not after the wait
            // that keeps a copy from coming back while it was shown live)
            if (th.Copies.TryGetValue(key, out var c0) && c0.Kind == Kind.Helper && c0.Name != null)
            {
                var bits = c0.Name.Split('|');
                if (bits.Length > 2) VillagerSync.Instance?.AllowAgain(bits[2]);
            }
            if (th.Copies.TryGetValue(key, out var c) && c.Go != null && c.Kind != Kind.Effect) Vanish(c.Go); // effects go by their own message
            th.Copies.Remove(key);
        }

        /// <summary>Gone: its sprays (a burst as it vanishes) finish on their own, the rest goes now.</summary>
        private static void Vanish(GameObject go)
        {
            foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(false))
            {
                if (ps == null || !ps.isPlaying || ps.transform.parent == null) continue;
                if (ps.transform.parent.GetComponentInParent<ParticleSystem>() != null) continue; // goes with its parent spray
                ps.transform.SetParent(null, true);
                ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                Object.Destroy(ps.gameObject, 3f);
            }
            Object.Destroy(go);
        }

        /// <summary>All of theirs gone from here; <paramref name="puff"/>: they left our map, their pets / people go with a puff.</summary>
        private static void Clear(Theirs th, bool puff = false)
        {
            foreach (var c in th.Copies.Values)
            {
                if (c.Go == null || c.Kind == Kind.Effect) continue;
                if (puff && c.Kind == Kind.Helper && c.Go.activeInHierarchy) PlayerSync.Puff(c.Go.transform.position);
                Object.Destroy(c.Go);
            }
            th.Copies.Clear();
        }

        private static void Place(Copy c, float k)
        {
            var t = c.Go.transform;
            if (c.Local)
            {
                t.localPosition = Vector3.Lerp(t.localPosition, c.To, k);
                t.localRotation = Quaternion.Slerp(t.localRotation, Quaternion.Euler(0f, 0f, c.Rot), k);
                var ls = t.localScale; t.localScale = new Vector3(c.Scale.x, c.Scale.y, ls.z);
                return;
            }
            Vector3 to = (t.position - c.To).sqrMagnitude > 36f ? c.To : Vector3.Lerp(t.position, c.To, k);
            var rot = Quaternion.Slerp(t.rotation, Quaternion.Euler(0f, 0f, c.Rot), k);
            if (c.Rb != null && c.Body) { c.Rb.MovePosition(to); c.Rb.MoveRotation(rot.eulerAngles.z); }
            else t.SetPositionAndRotation(to, rot);
            // world size -> its own size under whatever holds it
            var ps = t.parent != null ? t.parent.lossyScale : Vector3.one;
            var cur = t.localScale;
            float sx = Mathf.Abs(ps.x) < 1e-4f ? c.Scale.x : c.Scale.x / ps.x, sy = Mathf.Abs(ps.y) < 1e-4f ? c.Scale.y : c.Scale.y / ps.y;
            if (Mathf.Abs(cur.x - sx) > 1e-3f || Mathf.Abs(cur.y - sy) > 1e-3f) t.localScale = new Vector3(sx, sy, cur.z);
        }

        private static void MoveCopies()
        {
            if (_theirs.Count == 0) return;
            float k = 1f - Mathf.Exp(-30f * Time.deltaTime);
            foreach (var th in _theirs.Values)
            {
                if (th.Copies.Count == 0) continue;
                if (Time.unscaledTime - th.Heard > 2f || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene)
                {
                    Clear(th, PlayerSync.Calm && CoopFlow.InSharedWorld && !Santhai.IsLoadingScene); // gone quiet: they left the world
                    continue;
                }
                foreach (var c in th.Copies.Values)
                {
                    if (c.Go == null) continue;
                    if (c.Placed) Place(c, k);
                    // something here hung a thing on it (a target arrow...): not on theirs, so not here
                    if (c.Kind != Kind.Effect && c.T != null && Time.unscaledTime >= c.NextCheck)
                    {
                        c.NextCheck = Time.unscaledTime + 0.2f;
                        if (c.Go.GetComponentsInChildren<Transform>(true).Length != c.Children) HideUnknown(c);
                    }
                }
            }
        }

        // ================================================================== a push on a cart

        internal static void SendPush(ulong owner, int id, float dir)
        {
            var s = S;
            if (s == null) return;
            using var w = Protocol.BeginOwned(MsgType.LivePush, s.Me.m_SteamID, out var ms);
            w.Write(owner); w.Write(id); w.Write(dir);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void ReceivePush(ulong from, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                ulong owner = r.ReadUInt64(); int id = r.ReadInt32(); float dir = r.ReadSingle();
                if (S == null || owner != S.Me.m_SteamID) return;
                var o = _ours.Find(x => x.Kind == Kind.Skill && x.Id == id);
                if (o == null || o.Go == null) return;
                var rb = o.Go.GetComponent<Rigidbody2D>();
                float force = 30f;
                var tank = o.Go.GetComponent<TankSkill>();
                if (tank != null) force = tank.PushForce;
                if (rb != null) rb.AddForce(new Vector2(dir * force, 0f), ForceMode2D.Impulse);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Cart push: {e.Message}"); }
        }

        // ================================================================== tick

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby)
            {
                foreach (var th in _theirs.Values) Clear(th);
                _theirs.Clear(); _ours.Clear(); _ourRoots.Clear();
                return;
            }
            ScanFollowers();
            Stream();
            MoveCopies();
        }

        // ================================================================== pets and NPCs following us

        private static float _nextFollowScan;

        /// <summary>
        /// Our pets and the NPCs following us (the game's follower list, "Following"): they live on our machine like
        /// skill helpers; the others see them move, look and act the same, and their monsters can go after them.
        /// </summary>
        private static void ScanFollowers()
        {
            if (Time.unscaledTime < _nextFollowScan || Can == Active.No || S.Peers.Count == 0) return;
            _nextFollowScan = Time.unscaledTime + 1f;
            var nm = Santhai.npcManger;
            var player = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (nm == null || player == null) return;
            var following = new HashSet<string>();
            if (nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && f.SceneStay == "Following" && !string.IsNullOrEmpty(f.UID)) following.Add(f.UID);
            var scene = SceneManager.GetActiveScene();
            // A copy of someone else's (kept for them / copied from the map's controller): never ours, even with the
            // same id (quest people like the white bear have one fixed id for every player).
            bool Others(NPCCharacter n)
            {
                if (n.GetComponent<StayCopy>() != null || n.GetComponent<LiveTarget>() != null) return true;
                var ot = n.GetComponent<OwnerTag>();
                if (ot != null && ot.Owner != S.Me.m_SteamID) return true;
                return VillagerSync.IsCopy(n);
            }
            var ridden = AnimalSync.Ridden(); // sat on: shown live while we ride it (whoever's it is)
            var plowed = AnimalSync.Plowed(); // plowing for us: the game drives it here, shown live too
            bool Steered(NPCCharacter n) => n != null && (n == ridden || n == plowed);
            bool Ours(NPCCharacter n) => (Steered(n) && n.GetComponent<LiveTarget>() == null) ||
                                         !Others(n) && (!string.IsNullOrEmpty(n.UID) && following.Contains(n.UID)) ||
                                         (n.IsPet && n.Team == player.Team && n.Team != 0 && !StaySync.IsStay(n) && n.GetComponent<StayCopy>() == null && (n.GetComponent<OwnerTag>() == null || n.GetComponent<OwnerTag>().Owner == S.Me.m_SteamID));
            // left in a map now (or handed over): not following us any more, the map shows it from now on
            for (int i = _ours.Count - 1; i >= 0; i--)
            {
                var o = _ours[i];
                if (o.Kind != Kind.Helper || o.Name == null || o.Name.IndexOf('|') < 0 || o.Go == null) continue;
                var on = o.Go.GetComponent<NPCCharacter>();
                if (on == null || Ours(on)) continue;
                _ourRoots[o.Go.transform.root.gameObject.GetInstanceID()] = Time.unscaledTime + 3f;
                _ours.RemoveAt(i);
                SendGone(o);
                Plugin.Log.LogInfo($"'{on.NPCKey}' doesn't follow us any more: not shown live now.");
                AnimalSync.RideEnded(on);
            }
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.IsPlayer || !n.IsAlive || n.gameObject.scene != scene) continue;
                if (n.GetComponent<MonsterPuppet>() != null || n.GetComponent<LiveTarget>() != null || n.transform.root.name.StartsWith("SanthaiCoop")) continue;
                if ((Others(n) && !Steered(n)) || !Ours(n)) continue;
                var root = n.transform.root.gameObject;
                if (_ours.Exists(o => o.Go == root)) continue;
                string uidOf = AnimalSync.UidOf(n) ?? "KEY:" + n.NPCKey; // (a copy we ride: the real one's id, as the others know it)
                string fid = "|" + uidOf;
                if (!uidOf.StartsWith("KEY:") && _ours.Exists(o => o.Go != null && o.Name != null && o.Name.EndsWith(fid))) continue; // already shown (one per follower)
                // (the kind too: its prefab may not be loaded on their side; and which of ours, for its name and a rider on it)
                TrackHelper(root, NameOf(root) + "|" + n.NPCKey + "|" + uidOf);
                Plugin.Log.LogInfo($"{(n.IsPet ? "Pet" : "Follower")} '{n.NPCKey}' ({root.name}): live on the others' screens.");
            }
        }

        // ================================================================== what to follow

        private static HashSet<int> Snapshot()
        {
            var set = new HashSet<int>();
            foreach (var c in Object.FindObjectsOfType<CharacterSystem>(true)) set.Add(c.transform.root.gameObject.GetInstanceID());
            return set;
        }

        private static void CollectHelpers(HashSet<int> before, string skill)
        {
            if (before == null || Can == Active.No) return;
            var player = PlayerSync.LocalPlayer;
            int n = 0;
            foreach (var c in Object.FindObjectsOfType<CharacterSystem>(true))
            {
                var root = c.transform.root.gameObject;
                if (before.Contains(root.GetInstanceID()) || (player != null && root == player.transform.root.gameObject)) continue;
                if (root.name.StartsWith("SanthaiCoop") || c.GetComponent<MonsterPuppet>() != null) continue;
                before.Add(root.GetInstanceID());
                TrackHelper(root, NameOf(root));
                n++;
            }
            if (n > 0) Plugin.Log.LogInfo($"Helpers called up by {skill}: {n} (live on the others' screens).");
        }

        internal static string NameOf(GameObject go)
        {
            string n = go.name;
            int i = n.IndexOf("(Clone)");
            return (i >= 0 ? n.Substring(0, i) : n).Trim();
        }

        private static readonly HashSet<System.Type> _patchedTypes = new HashSet<System.Type>();
        private static Harmony _harmony;

        /// <summary>
        /// The scripts on one of our helpers / skill objects (a ghost's own fading code...): while they run, what they
        /// make is ours. Patched the first time such a script is seen.
        /// </summary>
        private static void PatchScriptsOf(GameObject go)
        {
            var asm = typeof(SkillBase).Assembly;
            foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                for (var t = mb.GetType(); t != null && t.Assembly == asm && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (!_patchedTypes.Add(t)) continue;
                    _harmony ??= new Harmony("SanthaiCoop.LiveRunning");
                    var pre = new HarmonyMethod(AccessTools.Method(typeof(RunningPatches), "Prefix"));
                    var fin = new HarmonyMethod(AccessTools.Method(typeof(RunningPatches), "Finalizer"));
                    foreach (var name in RunningPatches.Names)
                        foreach (var mi in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (mi.Name != name || mi.IsAbstract || mi.IsGenericMethod || RunningPatches.Done.Contains(mi)) continue;
                            RunningPatches.Done.Add(mi);
                            try { _harmony.Patch(mi, prefix: pre, finalizer: fin); }
                            catch (System.Exception e) { Plugin.Log.LogWarning($"Live patch {t.Name}.{name}: {e.Message}"); }
                        }
                }
            }
        }

        /// <summary>Code of our helpers and skill objects: Running is set meanwhile (what it makes is ours).</summary>
        [HarmonyPatch]
        private static class RunningPatches
        {
            internal static readonly string[] Names = { "Update", "LateUpdate", "FixedUpdate", "Start", "OnDestroy", "OnDisable", "OnTriggerEnter2D", "OnTriggerStay2D", "OnCollisionEnter2D" };
            internal static readonly HashSet<MethodBase> Done = new HashSet<MethodBase>();

            private static IEnumerable<MethodBase> TargetMethods()
            {
                var types = new List<System.Type> { typeof(AIController), typeof(NPCCharacter), typeof(CharacterSystem), typeof(NPCFriend), typeof(SplitCharacter), typeof(NPCBuffOther), typeof(AIRaider) };
                foreach (var t in typeof(SkillBase).Assembly.GetTypes())
                    if (t.IsClass && !t.IsAbstract && t.IsSubclassOf(typeof(SkillBase))) types.Add(t);
                var done = new HashSet<MethodBase>(); // (Harmony may ask more than once: the same list each time)
                foreach (var t in types)
                    foreach (var name in Names)
                        foreach (var mi in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                            if (mi.Name == name && !mi.IsAbstract && !mi.IsGenericMethod && done.Add(mi)) { Done.Add(mi); yield return mi; }
            }

            internal static void Prefix(Component __instance, out bool __state)
            {
                __state = _ourRoots.Count > 0 && __instance != null && IsOurs(__instance.gameObject);
                if (__state) Running++;
            }

            internal static System.Exception Finalizer(System.Exception __exception, bool __state)
            {
                if (__state && Running > 0) Running--;
                return __exception;
            }
        }

        [HarmonyPatch]
        private static class Patches
        {
            private static void Before(out HashSet<int> __state)
            {
                __state = null;
                try { if (Can == Active.Yes && S.Peers.Count > 0) __state = Snapshot(); } catch { }
            }

            private static void After(HashSet<int> __state, string skill)
            {
                try { CollectHelpers(__state, skill); } catch (System.Exception e) { Plugin.Log.LogWarning($"Helpers: {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(SkillSpawnThings), "Start")] private static void B1(out HashSet<int> __state) => Before(out __state);
            [HarmonyPostfix, HarmonyPatch(typeof(SkillSpawnThings), "Start")] private static void A1(HashSet<int> __state, SkillSpawnThings __instance) => After(__state, __instance != null ? __instance.name : "skill");

            [HarmonyPrefix, HarmonyPatch(typeof(WizardSkill1), "Start")] private static void B2(out HashSet<int> __state) => Before(out __state);
            [HarmonyPostfix, HarmonyPatch(typeof(WizardSkill1), "Start")] private static void A2(HashSet<int> __state) => After(__state, "Summon");

            [HarmonyPrefix, HarmonyPatch(typeof(WizardSkill7), "Start")] private static void B3(out HashSet<int> __state) => Before(out __state);
            [HarmonyPostfix, HarmonyPatch(typeof(WizardSkill7), "Start")] private static void A3(HashSet<int> __state) => After(__state, "Doppelganger");

            [HarmonyPrefix, HarmonyPatch(typeof(MerchantSlaver), "Start")] private static void B4(out HashSet<int> __state) => Before(out __state);
            [HarmonyPostfix, HarmonyPatch(typeof(MerchantSlaver), "Start")] private static void A4(HashSet<int> __state) => After(__state, "Minion");

            [HarmonyPrefix, HarmonyPatch(typeof(FarmRoam), "Start")] private static void B5(out HashSet<int> __state) => Before(out __state);
            [HarmonyPostfix, HarmonyPatch(typeof(FarmRoam), "Start")] private static void A5(HashSet<int> __state) => After(__state, "Rice Field Stampede");

            /// <summary>The Businessman's own balloon: it flies in over the map to its owner.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(MerchantOpenWarp), "Start")]
            private static void AfterBalloon()
            {
                try
                {
                    if (Can == Active.No) return;
                    var b = Object.FindObjectOfType<MerchantBallon>();
                    if (b != null && !b.name.StartsWith("SanthaiCoop")) { TrackHelper(b.gameObject, NameOf(b.gameObject)); Plugin.Log.LogInfo("My Ballon: live on the others' screens."); }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Balloon: {e.Message}"); }
            }
        }
    }

    /// <summary>A friend's helper on our screen (a target for our monsters).</summary>
    internal class LiveTarget : MonoBehaviour
    {
        public ulong Owner;
        public int Id;
    }

    [HarmonyPatch]
    internal static class LiveTargetPatches
    {
        /// <summary>Hits on a friend's helper here go to its owner; this copy itself never changes.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
        private static bool BeforeDamage(DamageManager __instance, DamagePackage dm)
        {
            if (__instance == null) return true;
            var t = __instance.GetComponent<LiveTarget>();
            if (t == null) return true;
            try { LiveSync.SendHit(t, dm); } catch { }
            return false;
        }

        /// <summary>Something dies: ours (a helper) makes its goodbye effects; anything else's are not ours to send.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
        private static void BeforeDead(DamageManager __instance, out int __state)
        {
            __state = 0;
            if (__instance == null) return;
            if (__instance.GetComponent<LiveTarget>() != null) { __state = 0; return; }
            if (LiveSync.IsOurs(__instance.gameObject)) { LiveSync.Running++; __state = 1; }
            else { LiveSync.Suppress++; __state = 2; }
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.Dead), typeof(bool))]
        private static void AfterDead(int __state)
        {
            if (__state == 1 && LiveSync.Running > 0) LiveSync.Running--;
            if (__state == 2 && LiveSync.Suppress > 0) LiveSync.Suppress--;
        }

        /// <summary>Someone's pet / follower (following them): nobody else does anything with it, it just says so.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(InteractiveTrigger), nameof(InteractiveTrigger.DoActive))]
        private static bool BeforeTouch(InteractiveTrigger __instance)
        {
            try
            {
                var t = __instance != null ? __instance.GetComponentInParent<LiveTarget>() : null;
                if (t == null) return true;
                var n = t.GetComponent<NPCCharacter>();
                var tag = t.GetComponent<OwnerTag>();
                var s = CoopSession.Instance;
                string who = s != null ? s.InGameName(t.Owner) : "?";
                string given = tag != null ? StaySync.NameOf(t.Owner, tag.Uid) : null;
                string name = n != null ? Lang.Npc(n, given) : given ?? "";
                Santhai.AddActionText(Lang.T($"{name}กำลังติดตาม{who}อยู่", $"{name} is following {who}"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                return false;
            }
            catch { return true; }
        }

        /// <summary>"Swap" on our copy of the controller's monster: the controller moves the real one.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.WarpThis))]
        private static bool BeforeWarp(NPCCharacter __instance)
        {
            var p = __instance != null ? __instance.GetComponent<MonsterPuppet>() : null;
            if (p == null) return true;
            try { MonsterSync.AskWarp(p); } catch { }
            return false;
        }

        /// <summary>Blink (CAPTAIN_5): where we went (for checking it).</summary>
        [HarmonyPostfix, HarmonyPatch(typeof(CaptainSkill5), nameof(CaptainSkill5.SkillActive))]
        private static void AfterBlink(bool __result)
        {
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            Plugin.Log.LogInfo($"Blink: {(__result ? "done" : "not done")}, now at {(p != null ? p.transform.position.ToString() : "-")}.");
        }
    }

    /// <summary>On someone else's cart here: our character bumping into it pushes their real cart.</summary>
    internal class PushRelay : MonoBehaviour
    {
        public ulong Owner;
        public int Id;
        private float _next;

        private void OnCollisionEnter2D(Collision2D col) => Push(col);
        private void OnCollisionStay2D(Collision2D col) { if (Time.unscaledTime >= _next) Push(col); }

        private void Push(Collision2D col)
        {
            var me = PlayerSync.LocalPlayer;
            if (col == null || col.collider == null || me == null || col.collider.transform.root != me.transform.root) return;
            // only from the side (standing on it is not pushing)
            if (col.collider.bounds.min.y > GetComponent<Collider2D>()?.bounds.center.y) return;
            _next = Time.unscaledTime + 0.5f;
            float dir = col.collider.transform.position.x > transform.position.x ? -1f : 1f;
            LiveSync.SendPush(Owner, Id, dir);
        }
    }
}
