using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// A visual-only copy of the player rig that shows another player. Built by cloning the local player while
    /// inactive and stripping every script, collider and rigidbody, so the game never sees it as a character.
    /// </summary>
    internal class RemoteAvatar
    {
        public readonly ulong Owner;
        public string Name;
        public GameObject Root;
        public float LastStateTime;
        /// <summary>When (our clock) this player entered the map it is in now.</summary>
        public float ArrivedAt;
        /// <summary>The player's character is alive (dead players aren't monster targets).</summary>
        public bool Alive = true;
        /// <summary>Lying in bed: hold the pose still once it has settled.</summary>
        public bool Resting;
        public float RestingSince;
        private bool Settled => Resting && Time.unscaledTime - RestingSince > 1f;

        // latest network state
        public bool HasPlayer;
        public string Scene = "";
        private Vector3 _target;
        /// <summary>Latest position this player reported (in <see cref="Scene"/>).</summary>
        public Vector3 Target => _target;
        private float _face = 1f;
        private bool _snap = true;

        private Animator _animator;
        private Vector3 _baseScale;
        private readonly Dictionary<string, Transform> _byPath = new Dictionary<string, Transform>();
        private byte[] _pendingAppearance;
        private readonly int[] _layerHash = new int[8];

        private static Dictionary<string, Sprite> _sprites;
        private static float _spritesBuiltAt = -999f;

        public RemoteAvatar(ulong owner, string name)
        {
            Owner = owner;
            Name = name;
        }

        public bool Visible => Root != null && Root.activeSelf;

        // ------------------------------------------------------------------ build / destroy

        /// <summary>Creates the puppet from the local player's rig; returns false if there is no local player.</summary>
        public bool EnsureBuilt(GameObject localPlayer)
        {
            if (Root != null) return true;
            if (localPlayer == null) return false;

            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false); // the clone stays inactive here, so none of its scripts ever run
            try
            {
                var clone = UnityEngine.Object.Instantiate(localPlayer, staging.transform, false);
                clone.name = "Coop_" + Owner;
                Strip(clone);

                clone.transform.SetParent(null, false);
                SceneManager.MoveGameObjectToScene(clone, SceneManager.GetActiveScene());
                clone.transform.position = localPlayer.transform.position;
                clone.transform.rotation = Quaternion.identity;
                var s = localPlayer.transform.lossyScale;
                _baseScale = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
                clone.transform.localScale = _baseScale;

                _animator = clone.GetComponent<Animator>();
                if (_animator != null)
                {
                    _animator.applyRootMotion = false;
                    _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    _animator.fireEvents = false; // events target the game's scripts, which the puppet does not have
                }

                Root = clone;
                _poseParts = null; _shadow = null;
                _shown = null;
                _hand = _weapon = null;
                _gripInit = false;
                Root.SetActive(false);
                IndexPaths();
                _snap = true;
                if (_pendingAppearance != null) ApplyAppearance(_pendingAppearance);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Could not build avatar for {Name}: {e}");
                return false;
            }
            finally
            {
                UnityEngine.Object.Destroy(staging);
            }
        }

        private static readonly Type[] Keep =
        {
            typeof(Transform), typeof(SpriteRenderer), typeof(Animator), typeof(UnityEngine.Rendering.SortingGroup),
            typeof(MeshRenderer), typeof(MeshFilter), typeof(SpriteMask),
            // the player's own effects (buff dust, auras, gem glow): switched on/off like the owner's
            typeof(ParticleSystem), typeof(ParticleSystemRenderer),
        };

        private static void Strip(GameObject go)
        {
            // Several passes: a component cannot be removed while another one on the object requires it.
            for (int pass = 0; pass < 4; pass++)
            {
                bool any = false;
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                {
                    if (c == null || Array.IndexOf(Keep, c.GetType()) >= 0) continue;
                    if (EffectSync.IsLight(c.GetType())) continue; // auras, glows: switched on/off with their object
                    if (c is Transform) continue;
                    try { UnityEngine.Object.DestroyImmediate(c); any = true; } catch { /* retried next pass */ }
                }
                if (!any) break;
            }
        }

        private void IndexPaths()
        {
            _byPath.Clear();
            foreach (var t in Root.GetComponentsInChildren<Transform>(true))
                if (t != Root.transform) _byPath[PlayerSync.PathOf(t, Root.transform)] = t;
        }

        public void Destroy()
        {
            if (Root != null) UnityEngine.Object.Destroy(Root);
            Root = null;
            _poseParts = null;
        }

        // ------------------------------------------------------------------ network input

        public void ApplyState(BinaryReader r)
        {
            LastStateTime = Time.unscaledTime;
            HasPlayer = r.ReadBoolean();
            if (!HasPlayer) return;

            string scene = r.ReadString();
            if (scene != Scene) _snap = true;
            Scene = scene;
            _target = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            _face = r.ReadSByte() < 0 ? -1f : 1f;

            float animSpeed = r.ReadSingle();
            bool still = Settled; // lying in bed: keep the settled look, read and drop the rest
            int layers = r.ReadByte();
            for (int i = 0; i < layers; i++)
            {
                int hash = r.ReadInt32();
                float time = r.ReadSingle();
                if (still || _animator == null || !_animator.isActiveAndEnabled || i >= _animator.layerCount || i >= _layerHash.Length) continue;
                if (_layerHash[i] != hash && !(Settled && _layerHash[i] != 0))
                {
                    if (Riding && _layerHash[i] != 0 && !Steady(i, hash)) continue;
                    _layerHash[i] = hash;
                    if (_animator.HasState(i, hash)) _animator.Play(hash, i, time);
                }
            }
            int paramCount = r.ReadByte();
            AnimatorControllerParameter[] ps = _animator != null ? _animator.parameters : null;
            for (int i = 0; i < paramCount; i++)
            {
                float v = r.ReadSingle();
                if (still || ps == null || i >= ps.Length || !_animator.isActiveAndEnabled) continue;
                switch (ps[i].type)
                {
                    case AnimatorControllerParameterType.Float: _animator.SetFloat(ps[i].nameHash, v); break;
                    case AnimatorControllerParameterType.Int: _animator.SetInteger(ps[i].nameHash, (int)v); break;
                    case AnimatorControllerParameterType.Bool: _animator.SetBool(ps[i].nameHash, v != 0f); break;
                }
            }
            if (_animator != null && !still) _animator.speed = animSpeed;

            int poses = r.ReadUInt16();
            bool keep = Settled && _pose.Length == poses * 3;
            if (_pose.Length != poses * 3) _pose = new float[poses * 3];
            for (int i = 0; i < _pose.Length; i++) { float v = r.ReadSingle(); if (!keep) _pose[i] = v; }
            _hasPose = poses > 0;
            _hasWeaponRel = r.ReadBoolean();
            if (_hasWeaponRel)
            {
                int hand = r.ReadByte();
                if (hand != _handIndex) { _handIndex = hand; _hand = null; _gripInit = false; }
                _weaponRel = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                _weaponRelZ = r.ReadSingle();
            }
            if (r.ReadBoolean())
            {
                string id = r.ReadString();
                if (id != _mountId)
                {
                    _mountId = id;
                    Plugin.Log.LogInfo($"{Name} rides {(id.Length > 0 ? id : "something")}: shown live as they sit on it.");
                }
                _rideRot = r.ReadSingle();
                _rideScale = new Vector2(r.ReadSingle(), r.ReadSingle());
            }
            else _mountId = null;
        }

        // riding: shown exactly as the rider sits (where, tilt, size and side), moved like live copies
        private string _mountId;
        private float _rideRot;
        private Vector2 _rideScale = Vector2.one;
        private readonly int[] _pendHash = new int[8];
        private readonly int[] _pendSeen = new int[8];
        private bool Riding => _mountId != null;

        /// <summary>While riding, a layer's state changes only once it has been the same for a few updates (no flicker).</summary>
        private bool Steady(int i, int hash)
        {
            if (_pendHash[i] != hash) { _pendHash[i] = hash; _pendSeen[i] = 1; return false; }
            return ++_pendSeen[i] >= 3;
        }

        private float[] _pose = new float[0];
        private float[] _shown;
        private bool _hasWeaponRel;
        private Vector3 _weaponRel;
        private float _weaponRelZ;
        private Transform _hand, _weapon;
        private int _handIndex;
        private Vector3 _gripShown;
        private float _gripShownZ;
        private bool _gripInit;
        private Transform[] _poseParts;
        private bool _hasPose;

        /// <summary>Called in LateUpdate (after the animator): rotations the owner's scripts set.</summary>
        public void ApplyPose()
        {
            if (!_hasPose || Root == null || !Root.activeSelf) return;
            if (_poseParts == null)
            {
                var paths = PlayerSync.PosePathsFor(Root.transform);
                _poseParts = new Transform[paths.Count];
                for (int i = 0; i < paths.Count; i++) _poseParts[i] = Root.transform.Find(paths[i]);
            }
            if (_poseParts.Length * 3 != _pose.Length) return; // different rig: leave the animation alone

            // Snapshots arrive ~20x a second; glide toward the latest one every frame so it looks as smooth as the
            // local frame rate (big jumps, e.g. after a teleport, snap straight there).
            if (_shown == null || _shown.Length != _pose.Length) { _shown = (float[])_pose.Clone(); }
            float k = 1f - Mathf.Exp(-25f * Time.deltaTime);
            for (int i = 0; i < _poseParts.Length; i++)
            {
                var p = _poseParts[i];
                if (p == null) continue;
                int b = i * 3;
                float x = _shown[b], y = _shown[b + 1], z = _shown[b + 2];
                if (Mathf.Abs(_pose[b] - x) + Mathf.Abs(_pose[b + 1] - y) > 2f || Mathf.Abs(Mathf.DeltaAngle(z, _pose[b + 2])) > 120f)
                { x = _pose[b]; y = _pose[b + 1]; z = _pose[b + 2]; }
                else
                {
                    x = Mathf.Lerp(x, _pose[b], k);
                    y = Mathf.Lerp(y, _pose[b + 1], k);
                    z = Mathf.LerpAngle(z, _pose[b + 2], k);
                }
                _shown[b] = x; _shown[b + 1] = y; _shown[b + 2] = z;
                var lp = p.localPosition;
                p.localPosition = new Vector3(x, y, lp.z);
                var e = p.localEulerAngles;
                p.localEulerAngles = new Vector3(e.x, e.y, z);
            }

            // Keep the weapon in the hand (the arm swings in an arc; moving the weapon on its own would cut corners).
            if (_hasWeaponRel)
            {
                if (_hand == null) _hand = Root.transform.Find(PlayerSync.WeaponHandPaths[Mathf.Clamp(_handIndex, 0, 1)]);
                if (_weapon == null) _weapon = Root.transform.Find(PlayerSync.WeaponPath);
                if (_hand != null && _weapon != null)
                {
                    // Glide toward the latest grip like the rest of the body (snap on big changes, e.g. hand switch).
                    float kw = 1f - Mathf.Exp(-25f * Time.deltaTime);
                    if (!_gripInit || (_gripShown - _weaponRel).sqrMagnitude > 1f || Mathf.Abs(Mathf.DeltaAngle(_gripShownZ, _weaponRelZ)) > 120f)
                    { _gripShown = _weaponRel; _gripShownZ = _weaponRelZ; _gripInit = true; }
                    else
                    {
                        _gripShown = Vector3.Lerp(_gripShown, _weaponRel, kw);
                        _gripShownZ = Mathf.LerpAngle(_gripShownZ, _weaponRelZ, kw);
                    }
                    _weapon.position = _hand.TransformPoint(_gripShown);
                    _weapon.rotation = _hand.rotation * Quaternion.Euler(0f, 0f, _gripShownZ);
                }
            }
        }

        /// <summary>Applies sprite / active flags. Objects this player does not have are hidden.</summary>
        public void ApplyAppearance(byte[] data)
        {
            _pendingAppearance = data;
            if (Root == null) return;

            var seen = new HashSet<Transform>();
            using (var r = Protocol.OpenPayload(data))
            {
                int count = r.ReadUInt16();
                for (int i = 0; i < count; i++)
                {
                    string path = r.ReadString();
                    bool active = r.ReadBoolean();
                    bool hasPs = r.ReadBoolean();
                    bool emitting = hasPs && r.ReadBoolean();
                    bool hasSr = r.ReadBoolean();
                    string spriteName = null; bool srEnabled = false; Color32 color = default; bool flipX = false, flipY = false; int order = 0;
                    if (hasSr)
                    {
                        spriteName = r.ReadString();
                        srEnabled = r.ReadBoolean();
                        color = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                        flipX = r.ReadBoolean();
                        flipY = r.ReadBoolean();
                        order = r.ReadInt32();
                    }

                    if (!_byPath.TryGetValue(path, out var t) || t == null) continue;
                    seen.Add(t);
                    if (t.gameObject.activeSelf != active) t.gameObject.SetActive(active);
                    if (hasPs)
                    {
                        var ps = t.GetComponent<ParticleSystem>();
                        if (ps != null)
                        {
                            if (emitting && !ps.isEmitting) ps.Play(false);
                            else if (!emitting && ps.isEmitting) ps.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                        }
                    }
                    if (!hasSr) continue;
                    var sr = t.GetComponent<SpriteRenderer>();
                    if (sr == null) continue;
                    sr.sprite = string.IsNullOrEmpty(spriteName) ? null : FindSprite(spriteName);
                    sr.enabled = srEnabled;
                    sr.color = color;
                    sr.flipX = flipX;
                    sr.flipY = flipY;
                    sr.sortingOrder = order;
                }
            }

            foreach (var kv in _byPath)
                if (kv.Value != null && !seen.Contains(kv.Value) && kv.Value.gameObject.activeSelf)
                    kv.Value.gameObject.SetActive(false);
        }

        private static Sprite FindSprite(string key)
        {
            if (_sprites == null) RebuildSpriteIndex();
            if (_sprites.TryGetValue(key, out var s) && s != null) return s;
            // Sprites load lazily (e.g. an item this player has never seen): rescan, at most every 2 s.
            if (Time.unscaledTime - _spritesBuiltAt > 2f)
            {
                RebuildSpriteIndex();
                if (_sprites.TryGetValue(key, out s)) return s;
            }
            // (an older friend: the name alone)
            int cut = key.IndexOf((char)31);
            return cut > 0 && _sprites.TryGetValue(key.Substring(0, cut), out s) ? s : null;
        }

        private static void RebuildSpriteIndex()
        {
            _sprites = new Dictionary<string, Sprite>();
            foreach (var s in Resources.FindObjectsOfTypeAll<Sprite>())
            {
                if (s == null) continue;
                if (!_sprites.ContainsKey(s.name)) _sprites[s.name] = s;
                string full = EffectSync.SpriteKey(s); // the same name in another colour: the right one by its sheet
                if (!_sprites.ContainsKey(full)) _sprites[full] = s;
            }
            _spritesBuiltAt = Time.unscaledTime;
        }

        // ------------------------------------------------------------------ per frame

        public void Tick(bool shouldShow, Vector3 offset)
        {
            if (Root == null) return;
            if (Root.activeSelf != shouldShow)
            {
                Root.SetActive(shouldShow);
                if (shouldShow) { _snap = true; Array.Clear(_layerHash, 0, _layerHash.Length); }
            }
            if (!shouldShow) return;

            Vector3 target = _target + offset;
            var tr = Root.transform;
            if (Settled && (tr.position - target).sqrMagnitude < 4f) target = tr.position; // lying still
            if (_snap || (tr.position - target).sqrMagnitude > 25f) // teleports / scene changes jump straight there
            {
                tr.position = target;
                _snap = false;
            }
            else
            {
                // riding: as quick as the live copy of the animal under them (they move together)
                tr.position = Vector3.Lerp(tr.position, target, 1f - Mathf.Exp((Riding ? -30f : -15f) * Time.deltaTime));
            }
            if (Riding)
            {
                float k = 1f - Mathf.Exp(-30f * Time.deltaTime);
                tr.rotation = Quaternion.Euler(0f, 0f, Mathf.LerpAngle(tr.eulerAngles.z, _rideRot, k));
                tr.localScale = new Vector3(_rideScale.x, _rideScale.y, _baseScale.z);
            }
            else
            {
                if (tr.rotation != Quaternion.identity) tr.rotation = Quaternion.identity;
                tr.localScale = new Vector3(_baseScale.x * _face, _baseScale.y, _baseScale.z);
            }
            PlaceShadow();
        }

        private Transform _shadow;

        /// <summary>The shadow lies on the ground under the player, like the game puts the player's own there.</summary>
        private void PlaceShadow()
        {
            if (_shadow == null && !_byPath.TryGetValue("shadow", out _shadow)) return;
            if (_shadow == null) return;
            var p = Root.transform.position;
            var hit = Physics2D.Raycast(new Vector2(p.x, p.y + 0.2f), Vector2.down, 6f, 1 << 8);
            if (hit.collider != null)
            {
                _shadow.position = new Vector3(hit.point.x, hit.point.y, _shadow.position.z);
                _shadow.up = hit.normal;
            }
            else
            {
                _shadow.position = new Vector3(p.x, p.y, _shadow.position.z);
                _shadow.rotation = Quaternion.identity;
            }
        }

        /// <summary>World point just above the avatar's head, for the name tag.</summary>
        public Vector3 HeadPoint() => HeadPointCached(Root);

        private static readonly Dictionary<int, (Vector3 off, float until)> _headCache = new Dictionary<int, (Vector3, float)>();

        /// <summary>
        /// Above the head, worked out again only every 0.3 s (looking through every sprite of a body each time the
        /// screen draws made garbage every frame, and the game stuttered when it was cleaned up).
        /// </summary>
        public static Vector3 HeadPointCached(GameObject root)
        {
            int id = root.GetInstanceID();
            var p = root.transform.position;
            if (_headCache.TryGetValue(id, out var c) && Time.unscaledTime < c.until) return p + c.off;
            var h = HeadPointOf(root);
            if (_headCache.Count > 300) _headCache.Clear();
            _headCache[id] = (h - p, Time.unscaledTime + 0.5f);
            return h;
        }

        private static bool OnEffect(Transform t, Transform root)
        {
            for (var p = t; p != null && p != root; p = p.parent)
                if (p.name.StartsWith("SanthaiCoop") || p.GetComponent<ParticleSystem>() != null) return true;
            return false;
        }

        private static readonly List<SpriteRenderer> _srBuf = new List<SpriteRenderer>(256);

        public static Vector3 HeadPointOf(GameObject root)
        {
            var bounds = new Bounds(root.transform.position, Vector3.zero);
            bool first = true;
            _srBuf.Clear();
            root.GetComponentsInChildren(false, _srBuf); // (into one list: no new garbage each time)
            foreach (var sr in _srBuf)
            {
                if (!sr.enabled || sr.sprite == null) continue;
                // Not the effects on the body (a skill's warp light, a buff...): the name would float high above.
                if (OnEffect(sr.transform, root.transform)) continue;
                if (first) { bounds = sr.bounds; first = false; }
                else bounds.Encapsulate(sr.bounds);
            }
            return new Vector3(bounds.center.x, bounds.max.y + 0.15f, bounds.center.z);
        }
    }
}
