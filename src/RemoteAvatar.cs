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
            int layers = r.ReadByte();
            for (int i = 0; i < layers; i++)
            {
                int hash = r.ReadInt32();
                float time = r.ReadSingle();
                if (_animator == null || !_animator.isActiveAndEnabled || i >= _animator.layerCount || i >= _layerHash.Length) continue;
                if (_layerHash[i] != hash)
                {
                    _layerHash[i] = hash;
                    if (_animator.HasState(i, hash)) _animator.Play(hash, i, time);
                }
            }
            int paramCount = r.ReadByte();
            AnimatorControllerParameter[] ps = _animator != null ? _animator.parameters : null;
            for (int i = 0; i < paramCount; i++)
            {
                float v = r.ReadSingle();
                if (ps == null || i >= ps.Length || !_animator.isActiveAndEnabled) continue;
                switch (ps[i].type)
                {
                    case AnimatorControllerParameterType.Float: _animator.SetFloat(ps[i].nameHash, v); break;
                    case AnimatorControllerParameterType.Int: _animator.SetInteger(ps[i].nameHash, (int)v); break;
                    case AnimatorControllerParameterType.Bool: _animator.SetBool(ps[i].nameHash, v != 0f); break;
                }
            }
            if (_animator != null) _animator.speed = animSpeed;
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

        private static Sprite FindSprite(string name)
        {
            if (_sprites == null) RebuildSpriteIndex();
            if (_sprites.TryGetValue(name, out var s) && s != null) return s;
            // Sprites load lazily (e.g. an item this player has never seen): rescan, at most every 2 s.
            if (Time.unscaledTime - _spritesBuiltAt > 2f)
            {
                RebuildSpriteIndex();
                if (_sprites.TryGetValue(name, out s)) return s;
            }
            return null;
        }

        private static void RebuildSpriteIndex()
        {
            _sprites = new Dictionary<string, Sprite>();
            foreach (var s in Resources.FindObjectsOfTypeAll<Sprite>())
                if (s != null && !_sprites.ContainsKey(s.name)) _sprites[s.name] = s;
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
            if (_snap || (tr.position - target).sqrMagnitude > 25f) // teleports / scene changes jump straight there
            {
                tr.position = target;
                _snap = false;
            }
            else
            {
                tr.position = Vector3.Lerp(tr.position, target, 1f - Mathf.Exp(-15f * Time.deltaTime));
            }
            tr.localScale = new Vector3(_baseScale.x * _face, _baseScale.y, _baseScale.z);
        }

        /// <summary>World point just above the avatar's head, for the name tag.</summary>
        public Vector3 HeadPoint() => HeadPointOf(Root);

        public static Vector3 HeadPointOf(GameObject root)
        {
            var bounds = new Bounds(root.transform.position, Vector3.zero);
            bool first = true;
            foreach (var sr in root.GetComponentsInChildren<SpriteRenderer>(false))
            {
                if (!sr.enabled || sr.sprite == null) continue;
                if (first) { bounds = sr.bounds; first = false; }
                else bounds.Encapsulate(sr.bounds);
            }
            return new Vector3(bounds.center.x, bounds.max.y + 0.15f, bounds.center.z);
        }
    }
}
