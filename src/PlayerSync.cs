using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Step 2: shows the other players' characters in your scene.
    /// Sends our player's position / facing / animator state ~15 times a second (unreliable) and our rig's
    /// sprites whenever they change (reliable). The host relays everything to the other clients.
    /// </summary>
    internal class PlayerSync : MonoBehaviour
    {
        public static PlayerSync Instance { get; private set; }

        /// <summary>Fake owner id used by the local echo test.</summary>
        public const ulong EchoOwner = 1;
        private static readonly Vector3 EchoOffset = new Vector3(1.6f, 0f, 0f);

        private const float StateInterval = 1f / 60f;
        private const float AppearanceCheckInterval = 0.5f;
        private const float AppearanceResendInterval = 10f;
        private const float AvatarTimeout = 4f;

        private readonly Dictionary<ulong, RemoteAvatar> _avatars = new Dictionary<ulong, RemoteAvatar>();
        /// <summary>Last appearance message per owner (ours included), sent to players who connect later.</summary>
        private readonly Dictionary<ulong, byte[]> _appearanceCache = new Dictionary<ulong, byte[]>();

        private float _nextState, _nextAppearanceCheck, _nextAppearanceResend;
        private ulong _lastAppearanceHash;
        private string _scene = "";
        private bool _dumpedRig;

        private GUIStyle _tagStyle, _tagShadow;

        private void Awake() => Instance = this;

        private void OnEnable()
        {
            SceneManager.activeSceneChanged += OnSceneChanged;
            Camera.onPreCull += BeforeCameraRender;
            Camera.onPostRender += AfterCameraRender;
        }

        private void OnDisable()
        {
            SceneManager.activeSceneChanged -= OnSceneChanged;
            Camera.onPreCull -= BeforeCameraRender;
            Camera.onPostRender -= AfterCameraRender;
        }

        // The bag / character panel shows our character through its own camera (CharacterCamPreview) pointed at our
        // player; other players standing next to us would show up in it too. Hide them just for that camera.
        private readonly List<Renderer> _hiddenForPreview = new List<Renderer>();

        private static bool IsPreviewCamera(Camera c) =>
            c != null && c != Camera.main && (c.GetComponent<CharacterCamPreview>() != null || c.GetComponentInParent<CharacterCamPreview>() != null);

        private void BeforeCameraRender(Camera c)
        {
            if (_avatars.Count == 0 || !IsPreviewCamera(c)) return;
            // Renderers only: switching the object off would reset its animation.
            foreach (var a in _avatars.Values)
            {
                if (a.Root == null || !a.Root.activeSelf) continue;
                foreach (var r in a.Root.GetComponentsInChildren<Renderer>())
                    if (r.enabled) { r.enabled = false; _hiddenForPreview.Add(r); }
            }
        }

        private void AfterCameraRender(Camera c)
        {
            if (_hiddenForPreview.Count == 0) return;
            foreach (var r in _hiddenForPreview) if (r != null) r.enabled = true;
            _hiddenForPreview.Clear();
        }

        private void OnSceneChanged(Scene from, Scene to)
        {
            _scene = to.name;
            // Avatars live in the scene and die with it; rebuild them from the new scene's player.
            foreach (var a in _avatars.Values) a.Destroy();
        }

        internal static GameObject LocalPlayer
        {
            get
            {
                var pm = Santhai.playerManager;
                return pm != null && pm.Player != null ? pm.Player.gameObject : null;
            }
        }

        // ------------------------------------------------------------------ send

        private void Update()
        {
            Watchdog.Step = "PlayerSync";
            var s = CoopSession.Instance;
            bool online = s != null && s.InLobby && s.Peers.Count > 0;
            bool echo = Plugin.EchoTest.Value;
            if (string.IsNullOrEmpty(_scene)) _scene = SceneManager.GetActiveScene().name;

            if ((online || echo) && Time.unscaledTime >= _nextState)
            {
                _nextState = Time.unscaledTime + StateInterval;
                ulong me = s != null ? s.Me.m_SteamID : 0;
                // Others only see us while we stand in the shared (host's) world; our own world stays private.
                bool shared = CoopFlow.InSharedWorld;
                byte[] state = BuildState(me, shared);
                if (online) s.SendOwned(state, reliable: false);
                if (echo) Receive(EchoOwner, Copy(shared ? state : BuildState(me, true), EchoOwner));
            }

            if ((online || echo) && Time.unscaledTime >= _nextAppearanceCheck)
            {
                _nextAppearanceCheck = Time.unscaledTime + AppearanceCheckInterval;
                var player = LocalPlayer;
                if (player != null)
                {
                    if (!_dumpedRig) { _dumpedRig = true; DumpRig(player); }
                    byte[] app = BuildAppearance(player, s != null ? s.Me.m_SteamID : 0);
                    ulong hash = Fnv(app, 9);
                    bool resend = Time.unscaledTime >= _nextAppearanceResend;
                    if (hash != _lastAppearanceHash || resend)
                    {
                        _lastAppearanceHash = hash;
                        _nextAppearanceResend = Time.unscaledTime + AppearanceResendInterval;
                        if (s != null) _appearanceCache[s.Me.m_SteamID] = app;
                        if (online) s.SendOwned(app, reliable: true);
                        if (echo) Receive(EchoOwner, Copy(app, EchoOwner));
                    }
                }
            }

            TickAvatars(s, echo);
        }

        private static byte[] Copy(byte[] data, ulong owner)
        {
            var c = (byte[])data.Clone();
            Protocol.SetOwner(c, owner);
            return c;
        }

        private byte[] BuildState(ulong me, bool includePlayer)
        {
            var player = includePlayer ? LocalPlayer : null;
            using var w = Protocol.BeginOwned(MsgType.PlayerState, me, out var ms);
            w.Write(player != null ? CoopSession.LocalCharacterName() : "");
            w.Write(Time.timeSinceLevelLoad); // how long we've been in this map (who controls its monsters)
            var pc = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            w.Write(pc == null || pc.IsAlive);
            w.Write(player != null);
            if (player != null)
            {
                var t = player.transform;
                w.Write(HomeMaps.MapIdOf(_scene));
                w.Write(t.position.x); w.Write(t.position.y); w.Write(t.position.z);
                w.Write((sbyte)(t.lossyScale.x < 0 ? -1 : 1));

                var anim = player.GetComponent<Animator>();
                if (anim != null && anim.isActiveAndEnabled)
                {
                    w.Write(anim.speed);
                    int layers = Mathf.Min(anim.layerCount, 8);
                    w.Write((byte)layers);
                    for (int i = 0; i < layers; i++)
                    {
                        var info = anim.GetCurrentAnimatorStateInfo(i);
                        w.Write(info.fullPathHash);
                        w.Write(info.normalizedTime % 1f);
                    }
                    var ps = anim.parameters;
                    int n = Mathf.Min(ps.Length, 255);
                    w.Write((byte)n);
                    for (int i = 0; i < n; i++)
                    {
                        switch (ps[i].type)
                        {
                            case AnimatorControllerParameterType.Float: w.Write(anim.GetFloat(ps[i].nameHash)); break;
                            case AnimatorControllerParameterType.Int: w.Write((float)anim.GetInteger(ps[i].nameHash)); break;
                            case AnimatorControllerParameterType.Bool: w.Write(anim.GetBool(ps[i].nameHash) ? 1f : 0f); break;
                            default: w.Write(0f); break; // triggers: the played state already carries the result
                        }
                    }
                }
                else
                {
                    w.Write(1f); w.Write((byte)0); w.Write((byte)0);
                }
                // The rig's pose as it really is (scripts move parts on top of the animation: aiming arms, weapon, head).
                if (_myPoseRoot != t || _myPose == null)
                {
                    _myPoseRoot = t;
                    _myPose = new List<Transform>();
                    foreach (var path in PosePathsFor(t)) _myPose.Add(t.Find(path));
                }
                w.Write((ushort)_myPose.Count);
                foreach (var part in _myPose)
                {
                    if (part == null) { w.Write(0f); w.Write(0f); w.Write(0f); continue; }
                    var lp = part.localPosition;
                    w.Write(lp.x); w.Write(lp.y); w.Write(part.localEulerAngles.z);
                }
                // The weapon hangs off the body and is moved to the hand by script: send it relative to the hand,
                // so the copy keeps it in the hand through a swing instead of drifting.
                var weapon = t.Find(WeaponPath);
                var h1 = t.Find(WeaponHandPaths[0]);
                var h2 = t.Find(WeaponHandPaths[1]);
                Transform hand = null;
                byte handIndex = 0;
                if (weapon != null && (h1 != null || h2 != null))
                {
                    // Whichever hand holds it right now (the closer one).
                    float d1 = h1 != null ? (h1.position - weapon.position).sqrMagnitude : float.MaxValue;
                    float d2 = h2 != null ? (h2.position - weapon.position).sqrMagnitude : float.MaxValue;
                    if (d1 <= d2) { hand = h1; handIndex = 0; } else { hand = h2; handIndex = 1; }
                }
                w.Write(hand != null);
                if (hand != null)
                {
                    w.Write(handIndex);
                    var rel = hand.InverseTransformPoint(weapon.position);
                    w.Write(rel.x); w.Write(rel.y); w.Write(rel.z);
                    w.Write((Quaternion.Inverse(hand.rotation) * weapon.rotation).eulerAngles.z);
                }
            }
            w.Flush();
            return ms.ToArray();
        }

        internal const string WeaponPath = "body/weapon";
        internal static readonly string[] WeaponHandPaths = { "body/arm1/arm", "body/arm2/arm" };

        private Transform _myPoseRoot;
        private List<Transform> _myPose;

        /// <summary>
        /// Rig parts whose pose is copied as-is (4 levels deep, no effects). Built the same way on every machine from
        /// the same character prefab and sorted by path, so the lists line up.
        /// </summary>
        /// <summary>Effects, lights and decorations: not part of the pose (keeps the message small).</summary>
        private static readonly string[] PoseSkipWords =
            { "fx", "gem", "effect", "light", "blood", "mask", "sick", "berserk", "reload", "shadow", "foam", "flash", "trail", "line", "bait", "chin", "sit" };

        internal static List<string> PosePathsFor(Transform root)
        {
            var list = new List<string>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == root) continue;
                int depth = 0;
                for (var p = t; p != null && p != root; p = p.parent) depth++;
                if (depth > 4) continue;
                // By name only: the avatar copy has its components stripped, the names stay the same everywhere.
                string path = PathOf(t, root);
                string lower = path.ToLowerInvariant();
                bool skip = false;
                foreach (var word in PoseSkipWords) if (lower.Contains(word)) { skip = true; break; }
                if (!skip) list.Add(path);
            }
            list.Sort(System.StringComparer.Ordinal);
            return list;
        }

        private void LateUpdate()
        {
            // After the animators ran: put script-driven rotations on top, like on the owner's screen.
            foreach (var a in _avatars.Values) a.ApplyPose();
        }

        private static byte[] BuildAppearance(GameObject player, ulong me)
        {
            var root = player.transform;
            var all = player.GetComponentsInChildren<Transform>(true);
            using var w = Protocol.BeginOwned(MsgType.Appearance, me, out var ms);
            w.Write((ushort)Mathf.Min(all.Length - 1, ushort.MaxValue));
            foreach (var t in all)
            {
                if (t == root) continue;
                w.Write(PathOf(t, root));
                w.Write(t.gameObject.activeSelf);
                var ps = t.GetComponent<ParticleSystem>();
                w.Write(ps != null);
                if (ps != null) w.Write(ps.isEmitting);
                var sr = t.GetComponent<SpriteRenderer>();
                w.Write(sr != null);
                if (sr != null)
                {
                    w.Write(EffectSync.SpriteKey(sr.sprite));
                    w.Write(sr.enabled);
                    Color32 c = sr.color;
                    w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
                    w.Write(sr.flipX); w.Write(sr.flipY);
                    w.Write(sr.sortingOrder);
                }
            }
            w.Flush();
            return ms.ToArray();
        }

        internal static string PathOf(Transform t, Transform root)
        {
            var sb = new StringBuilder(t.name);
            for (var p = t.parent; p != null && p != root; p = p.parent) sb.Insert(0, p.name + "/");
            return sb.ToString();
        }

        private static ulong Fnv(byte[] data, int start)
        {
            ulong h = 14695981039346656037UL;
            for (int i = start; i < data.Length; i++) { h ^= data[i]; h *= 1099511628211UL; }
            return h;
        }

        // ------------------------------------------------------------------ receive

        /// <summary>Called by CoopSession for PlayerState / Appearance from anyone (already relayed by the host).</summary>
        public void Receive(ulong owner, byte[] data)
        {
            var s = CoopSession.Instance;
            if (s != null && owner == s.Me.m_SteamID) return;

            if (!_avatars.TryGetValue(owner, out var avatar))
            {
                string name = owner == EchoOwner ? "Echo (test)" : s != null ? s.InGameName(owner) : owner.ToString();
                avatar = new RemoteAvatar(owner, name);
                _avatars[owner] = avatar;
            }

            try
            {
                switch ((MsgType)data[0])
                {
                    case MsgType.PlayerState:
                        using (var r = Protocol.OpenPayload(data))
                        {
                            string charName = r.ReadString();
                            float inScene = r.ReadSingle();
                            avatar.Alive = r.ReadBoolean();
                            if (owner != EchoOwner && s != null && !string.IsNullOrEmpty(charName))
                            {
                                s.CharNames[owner] = charName;
                                avatar.Name = charName; // name tag above the head = character name
                            }
                            string sceneBefore = avatar.Scene;
                            avatar.ApplyState(r);
                            float arrived = Time.unscaledTime - inScene;
                            // Keep the earliest estimate for the same visit (latency only makes later guesses worse).
                            if (avatar.Scene != sceneBefore || avatar.ArrivedAt <= 0f || arrived < avatar.ArrivedAt - 1f || arrived > avatar.ArrivedAt + 2f)
                                avatar.ArrivedAt = arrived;
                        }
                        break;
                    case MsgType.Appearance:
                        _appearanceCache[owner] = data;
                        avatar.ApplyAppearance(data);
                        break;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Bad {(MsgType)data[0]} from {avatar.Name}: {e.Message}");
            }
        }

        /// <summary>Someone new connected: give them our look, and (host) everyone else's.</summary>
        public void OnPeerReady(Steamworks.CSteamID peer)
        {
            var s = CoopSession.Instance;
            foreach (var kv in _appearanceCache)
            {
                if (kv.Key == peer.m_SteamID || kv.Key == EchoOwner) continue;
                if (!s.IsHost && kv.Key != s.Me.m_SteamID) continue;
                SteamTransport.Send(peer, kv.Value, kv.Value.Length, reliable: true);
            }
        }

        /// <summary>A player left the lobby.</summary>
        public void OnPlayerLeft(ulong owner)
        {
            if (_avatars.TryGetValue(owner, out var a)) { a.Destroy(); _avatars.Remove(owner); }
            _appearanceCache.Remove(owner);
        }

        /// <summary>Where a player last said they were (any scene). False if we have no state from them in a world.</summary>
        /// <summary>Other players currently standing in <paramref name="scene"/> (in the shared world, heard from recently).</summary>
        public void OthersInScene(string scene, List<(ulong id, float arrivedAt)> into)
        {
            foreach (var a in _avatars.Values)
                if (a.Owner != EchoOwner && a.HasPlayer && a.Scene == scene && Time.unscaledTime - a.LastStateTime < 3f)
                    into.Add((a.Owner, a.ArrivedAt));
        }

        /// <summary>Another player's avatar here (null if not shown).</summary>
        internal GameObject AvatarRoot(ulong owner) => _avatars.TryGetValue(owner, out var a) && a.Visible ? a.Root : null;

        public bool IsAlive(ulong owner) => !_avatars.TryGetValue(owner, out var a) || a.Alive;

        /// <summary>Players lying in bed: their avatar holds still (no small back-and-forth from network updates).</summary>
        internal void SetResting(IEnumerable<ulong> ids)
        {
            var set = new HashSet<ulong>(ids);
            foreach (var a in _avatars.Values)
            {
                bool r = set.Contains(a.Owner);
                if (r != a.Resting) { a.Resting = r; a.RestingSince = Time.unscaledTime; }
            }
        }

        /// <summary>
        /// This player is playing in the world (also while a map of theirs loads: no news then for a while). Someone in
        /// the main menu or picking a character says so (no player) and doesn't count.
        /// </summary>
        public bool InWorld(ulong owner) =>
            _avatars.TryGetValue(owner, out var a) && a.HasPlayer && Time.unscaledTime - a.LastStateTime < 45f;

        /// <summary>This player's game sent its state in the last few seconds (they are in a world, not in a menu).</summary>
        public bool HeardRecently(ulong owner) =>
            _avatars.TryGetValue(owner, out var a) && a.HasPlayer && Time.unscaledTime - a.LastStateTime < 5f;

        public bool TryGetPlayer(ulong owner, out string scene, out Vector3 position)
        {
            scene = null; position = default;
            if (!_avatars.TryGetValue(owner, out var a) || !a.HasPlayer || a.LastStateTime <= 0) return false;
            scene = a.Scene;
            position = a.Target;
            return true;
        }

        public bool TryGetAvatarHead(ulong owner, out Vector3 head)
        {
            head = default;
            if (!_avatars.TryGetValue(owner, out var a) || !a.Visible) return false;
            head = a.HeadPoint();
            return true;
        }

        public static bool TryGetLocalHead(out Vector3 head)
        {
            head = default;
            var p = LocalPlayer;
            if (p == null) return false;
            head = RemoteAvatar.HeadPointOf(p);
            return true;
        }

        public void ClearAll()
        {
            foreach (var a in _avatars.Values) a.Destroy();
            _avatars.Clear();
            _appearanceCache.Clear();
        }

        // ------------------------------------------------------------------ avatars

        private void TickAvatars(CoopSession s, bool echo)
        {
            var player = LocalPlayer;
            List<ulong> dead = null;
            foreach (var kv in _avatars)
            {
                var a = kv.Value;
                if (a.Owner == EchoOwner && !echo) { (dead ??= new List<ulong>()).Add(kv.Key); continue; }
                if (Time.unscaledTime - a.LastStateTime > AvatarTimeout && a.LastStateTime > 0) { a.Destroy(); continue; }

                bool show = player != null && a.HasPlayer && a.Scene == HomeMaps.MapIdOf(_scene) && !Santhai.IsLoadingScene &&
                            (a.Owner == EchoOwner || CoopFlow.InSharedWorld);
                if (show && !a.EnsureBuilt(player)) show = false;
                a.Tick(show, a.Owner == EchoOwner ? EchoOffset : Vector3.zero);
            }
            if (dead != null) foreach (var id in dead) { _avatars[id].Destroy(); _avatars.Remove(id); _appearanceCache.Remove(id); }
        }

        /// <summary>
        /// A game panel covers the world (bag, map, settings, quests, a dialog...): name tags and chat bubbles are
        /// drawn on top of everything, so they hide meanwhile (same panels the game pauses for).
        /// </summary>
        internal static bool GameUiCovering
        {
            get
            {
                var hud = Santhai.HUD;
                if (hud == null) return false;
                try
                {
                    return (hud.inventory1 != null && hud.inventory1.gameObject.activeSelf) ||
                           (hud.MiniMap != null && hud.MiniMap.gameObject.activeSelf) ||
                           (hud.InGameSetting != null && hud.InGameSetting.gameObject.activeSelf) ||
                           (hud.QuestLoader != null && hud.QuestLoader.gameObject.activeSelf) ||
                           (hud.RelationshipLoader != null && hud.RelationshipLoader.gameObject.activeSelf) ||
                           (hud.CompletedThings != null && hud.CompletedThings.gameObject.activeSelf) ||
                           (hud.HairShop != null && hud.HairShop.gameObject.activeSelf) ||
                           hud.IsDialogOpenned();
                }
                catch { return false; }
            }
        }

        private void OnGUI()
        {
            if ((_avatars.Count == 0 && OwnerTag.All.Count == 0) || GameUiCovering) return;
            var cam = Camera.main;
            if (cam == null) return;

            if (_tagStyle == null || _tagStyle.font != CoopUI.GameFont)
            {
                _tagStyle = new GUIStyle(GUI.skin.label) { font = CoopUI.GameFont, alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
                _tagStyle.normal.textColor = new Color(1f, 0.93f, 0.6f);
                _tagShadow = new GUIStyle(_tagStyle);
                _tagShadow.normal.textColor = new Color(0f, 0f, 0f, 0.8f);
            }
            int size = Mathf.RoundToInt(22f * Screen.height / 1080f * DisplaySettings.UiScale);
            _tagStyle.fontSize = _tagShadow.fontSize = size;

            foreach (var a in _avatars.Values)
            {
                if (!a.Visible) continue;
                Vector3 sp = cam.WorldToScreenPoint(a.HeadPoint());
                if (sp.z < 0) continue;
                var rect = new Rect(sp.x - 200, Screen.height - sp.y - size * 1.6f, 400, size * 1.5f);
                var shadow = rect; shadow.x += 2; shadow.y += 2;
                GUI.Label(shadow, a.Name, _tagShadow);
                GUI.Label(rect, a.Name, _tagStyle);
            }
            // pets / followers: whose they are (smaller, in their owner's colour)
            if (OwnerTag.All.Count == 0) return;
            int small = Mathf.Max(10, Mathf.RoundToInt(size * 0.75f));
            var old = (_tagStyle.fontSize, _tagShadow.fontSize, _tagStyle.normal.textColor);
            _tagStyle.fontSize = _tagShadow.fontSize = small;
            foreach (var t in OwnerTag.All)
            {
                if (t == null || !t.isActiveAndEnabled || string.IsNullOrEmpty(t.Label)) continue;
                Vector3 sp = cam.WorldToScreenPoint(RemoteAvatar.HeadPointOf(t.gameObject));
                if (sp.z < 0) continue;
                var rect = new Rect(sp.x - 150, Screen.height - sp.y - small * 1.5f, 300, small * 1.4f);
                var shadow = rect; shadow.x += 1; shadow.y += 1;
                _tagStyle.normal.textColor = Color.Lerp(t.Tint, Color.white, 0.35f);
                GUI.Label(shadow, t.Label, _tagShadow);
                GUI.Label(rect, t.Label, _tagStyle);
            }
            _tagStyle.fontSize = old.Item1; _tagShadow.fontSize = old.Item2; _tagStyle.normal.textColor = old.Item3;
        }

        // ------------------------------------------------------------------ debug

        private static void DumpRig(GameObject player)
        {
            var sb = new StringBuilder("Player rig (for debugging avatar sync):\n");
            foreach (var t in player.GetComponentsInChildren<Transform>(true))
            {
                int depth = 0;
                for (var p = t; p != player.transform && p != null; p = p.parent) depth++;
                if (depth > 6) continue;
                sb.Append(new string(' ', depth * 2)).Append(t.name).Append(t.gameObject.activeSelf ? "" : " (off)").Append(':');
                foreach (var c in t.GetComponents<Component>())
                    if (c != null && !(c is Transform)) sb.Append(' ').Append(c.GetType().Name);
                var sr = t.GetComponent<SpriteRenderer>();
                if (sr != null) sb.Append($" [sprite={(sr.sprite != null ? sr.sprite.name : "-")}]");
                sb.Append('\n');
            }
            Plugin.Log.LogInfo(sb.ToString());
        }
    }
}
