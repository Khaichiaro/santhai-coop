using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Text chat. Enter opens the input box, Enter sends, Esc cancels. While typing, the game's own key
    /// bindings are disabled (see <see cref="ChatBlocksGameKeysPatch"/>), so WASD / hotkeys don't move or act.
    /// Lines show bottom-left and fade after a while; new messages also pop up as a bubble over the speaker.
    /// </summary>
    internal class CoopChat : MonoBehaviour
    {
        public static CoopChat Instance { get; private set; }

        /// <summary>True while the chat box is open (and for one frame after it closes).</summary>
        public static bool BlockGameKeys => Instance != null && (Instance._typing || Time.frameCount <= Instance._blockUntilFrame);

        private const int MaxLength = 150;
        private const int MaxLines = 50;
        private const int VisibleLines = 8;
        private const float LineLifetime = 12f;
        private const float BubbleLifetime = 6f;
        private const float SendCooldown = 0.4f;
        private const float RefHeight = 1080f;
        private float _vh = RefHeight; // virtual screen height for the current UI scale (set each OnGUI)
        private const string InputControl = "SanthaiCoopChatInput";

        private struct Line { public string Who; public string Text; public float Time; public bool System; public bool Mine; }
        private readonly List<Line> _lines = new List<Line>();
        private readonly Dictionary<ulong, (string text, float until)> _bubbles = new Dictionary<ulong, (string, float)>();

        private bool _typing;
        private string _input = "";
        private int _openedFrame, _blockUntilFrame = -1;
        private bool _focusPending, _caretPending;
        private bool _commandOnly; // opened with "/" while not online: only commands
        private float _lastSend;
        private IMECompositionMode _imeBefore;

        private GUIStyle _line, _shadow, _field, _hint, _bubble;
        private Texture2D _panelTex, _bubbleTex, _tailTex;

        private void Awake() => Instance = this;

        private static bool ChatAvailable
        {
            get
            {
                var s = CoopSession.Instance;
                return (s != null && s.InLobby) || Plugin.EchoTest.Value;
            }
        }

        // ------------------------------------------------------------------ open / close

        private void Update()
        {
            if (_typing)
            {
                if (_commandOnly ? !InGame : !ChatAvailable) Close();
                return;
            }
            if (Santhai.IsLoadingScene || GameTextFieldFocused()) return;
            if (ChatAvailable && (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))) { Open(""); return; }
            // "/" opens the box with "/" typed (also when playing alone: commands such as /ilovekhaichiaro)
            if (InGame && (Input.GetKeyDown(KeyCode.Slash) || Input.GetKeyDown(KeyCode.KeypadDivide))) Open("/");
        }

        private static bool InGame => !CoopFlow.InMenu && Santhai.playerManager != null && Santhai.playerManager.Player != null;

        private static bool GameTextFieldFocused()
        {
            var es = UnityEngine.EventSystems.EventSystem.current;
            var go = es != null ? es.currentSelectedGameObject : null;
            if (go == null) return false;
            var legacy = go.GetComponent<UnityEngine.UI.InputField>();
            if (legacy != null && legacy.isFocused) return true;
            var tmp = go.GetComponent<TMPro.TMP_InputField>();
            return tmp != null && tmp.isFocused;
        }

        private void Open(string start)
        {
            _typing = true;
            _commandOnly = !ChatAvailable;
            _input = start;
            _openedFrame = Time.frameCount;
            _focusPending = true;
            _imeBefore = Input.imeCompositionMode;
            Input.imeCompositionMode = IMECompositionMode.On;
        }

        private void Close()
        {
            _typing = false;
            _input = "";
            _blockUntilFrame = Time.frameCount + 1; // the Enter/Esc that closed us must not reach the game
            Input.imeCompositionMode = _imeBefore;
            GUI.FocusControl(null);
        }

        // ------------------------------------------------------------------ send / receive

        private void Send(string text)
        {
            text = Clean(text);
            if (text.Length == 0) return;
            if (text[0] == '/') { RunCommand(text); return; } // commands stay on this machine
            if (!ChatAvailable) return; // (box opened with "/" while playing alone)
            if (Time.unscaledTime - _lastSend < SendCooldown) return;
            _lastSend = Time.unscaledTime;

            var s = CoopSession.Instance;
            ulong me = s != null && s.SteamReady ? s.Me.m_SteamID : 0;
            string myName = s != null && s.SteamReady ? s.InGameName(s.Me.m_SteamID) : "me";
            Add(myName, text, system: false, mine: true);
            _bubbles[me] = (text, Time.unscaledTime + BubbleLifetime);

            if (s != null && s.InLobby) s.SendOwned(Protocol.Chat(me, text), reliable: true);
            if (Plugin.EchoTest.Value) StartCoroutine(EchoBack(text));
        }

        private System.Collections.IEnumerator EchoBack(string text)
        {
            yield return new WaitForSecondsRealtime(0.6f);
            Receive(PlayerSync.EchoOwner, Protocol.Chat(PlayerSync.EchoOwner, text));
        }

        /// <summary>A chat line from another player (already relayed by the host).</summary>
        public void Receive(ulong owner, byte[] data)
        {
            var s = CoopSession.Instance;
            if (s != null && s.SteamReady && owner == s.Me.m_SteamID) return;
            string text;
            try { using (var r = Protocol.OpenPayload(data)) text = Clean(r.ReadString()); }
            catch { return; }
            if (text.Length == 0) return;

            string who = owner == PlayerSync.EchoOwner ? "Echo (test)" : s != null ? s.InGameName(owner) : owner.ToString();
            Add(who, text, system: false, mine: false);
            _bubbles[owner] = (text, Time.unscaledTime + BubbleLifetime);
        }

        // ------------------------------------------------------------------ commands

        private void RunCommand(string text)
        {
            string[] parts = text.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            var s = CoopSession.Instance;

            if (cmd.StartsWith("/ilovekhaichiaro"))
            {
                string v = cmd.Contains("=") ? cmd.Substring(cmd.IndexOf('=') + 1) : arg.ToLowerInvariant();
                bool on = v == "true" || v == "1" || v == "on";
                if (!on && v != "false" && v != "0" && v != "off") { System(Lang.T("/ilovekhaichiaro=true หรือ =false", "/ilovekhaichiaro=true or =false")); return; }
                Plugin.DebugUnlocked.Value = on;
                if (!on) { Plugin.DebugMode.Value = false; Plugin.EchoTest.Value = false; }
                System(on ? Lang.T("ปุ่ม debug เปิดแล้ว (F8)", "Debug buttons on (F8)") : Lang.T("ปุ่ม debug ปิดแล้ว", "Debug buttons off"));
                return;
            }

            switch (cmd)
            {
                case "/tp":
                case "/warp":
                {
                    if (!CoopFlow.CanWarp(out string why)) { System(Lang.T("วาร์ปไม่ได้: ", "Can't warp: ") + why); return; }
                    ulong target;
                    if (arg.Length == 0)
                    {
                        if (s.IsHost) { System(Lang.T("พิมพ์ /tp ชื่อเพื่อน  (เช่น /tp ", "Type /tp and a friend's name  (e.g. /tp ") + (s.Members.Count > 0 ? s.InGameName(s.Members[0].m_SteamID) : Lang.T("ชื่อ", "name")) + ")"); return; }
                        target = s.HostId.m_SteamID;
                    }
                    else if (!TryFindPlayer(s, arg, out target, out string err)) { System(err); return; }

                    string error = Lang.T("ระบบยังไม่พร้อม", "Not ready yet");
                    if (CoopFlow.Instance != null && CoopFlow.Instance.WarpTo(target, out error))
                        System(Lang.T("วาร์ปไปหา ", "Warping to ") + s.InGameName(target) + "...");
                    else System(Lang.T("วาร์ปไม่ได้: ", "Can't warp: ") + error);
                    return;
                }
                case "/home":
                case "/บ้าน":
                {
                    ulong owner = s.Me.m_SteamID;
                    if (arg.Length > 0 && !TryFindPlayer(s, arg, out owner, out string err)) { System(err); return; }
                    if (HomeMaps.VisitHouse(owner, out string why))
                        System(owner == s.Me.m_SteamID ? Lang.T("กลับบ้านตัวเอง...", "Going home...") : Lang.T("ไปบ้านของ " + s.InGameName(owner) + "...", "Going to " + s.InGameName(owner) + "'s house..."));
                    else System(Lang.T("ไปไม่ได้: ", "Can't go: ") + why);
                    return;
                }
                case "/help":
                case "/?":
                    System(Lang.T("คำสั่ง: /tp = วาร์ปไปหา host · /tp ชื่อ = วาร์ปไปหาคนนั้น  (เพื่อนใช้ได้เมื่อ host เปิด \"อนุญาตคำสั่ง\") · /home = กลับบ้านตัวเอง · /home ชื่อ = ไปบ้านเพื่อน", "Commands: /tp = warp to the host · /tp name = warp to that player  (friends can use it when the host turns on \"Allow commands\") · /home = go home · /home name = go to a friend's house"));
                    return;
                default:
                    System(Lang.T($"ไม่รู้จักคำสั่ง {cmd} — พิมพ์ /help", $"Unknown command {cmd}. Type /help"));
                    return;
            }
        }

        /// <summary>Finds a lobby member by (part of) their Steam name, case-insensitive.</summary>
        private static bool TryFindPlayer(CoopSession s, string query, out ulong id, out string error)
        {
            id = 0; error = null;
            var matches = new List<Steamworks.CSteamID>();
            foreach (var m in s.Members)
            {
                // Character name or Steam name.
                foreach (string name in new[] { s.InGameName(m.m_SteamID), s.NameOf(m) })
                {
                    if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) { id = m.m_SteamID; return true; }
                    if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 && !matches.Contains(m)) matches.Add(m);
                }
            }
            if (matches.Count == 1) { id = matches[0].m_SteamID; return true; }
            error = matches.Count == 0 ? Lang.T($"ไม่เจอผู้เล่นชื่อ \"{query}\"", $"No player named \"{query}\"") : Lang.T($"มีหลายคนที่ชื่อตรงกับ \"{query}\" — พิมพ์ชื่อให้เต็มกว่านี้", $"More than one player matches \"{query}\". Type more of the name");
            return false;
        }

        /// <summary>Local-only notice (someone joined / left).</summary>
        public void System(string text) => Add("", text, system: true, mine: false);

        private void Add(string who, string text, bool system, bool mine)
        {
            _lines.Add(new Line { Who = who, Text = text, Time = Time.unscaledTime, System = system, Mine = mine });
            if (_lines.Count > MaxLines) _lines.RemoveAt(0);
            Plugin.Log.LogInfo(system ? $"[chat] * {text}" : $"[chat] {who}: {text}");
        }

        private static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var chars = text.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').ToCharArray();
            for (int i = 0; i < chars.Length; i++) if (char.IsControl(chars[i])) chars[i] = ' ';
            text = new string(chars).Trim();
            return text.Length > MaxLength ? text.Substring(0, MaxLength) : text;
        }

        // ------------------------------------------------------------------ drawing

        private void EnsureStyles()
        {
            if (_line != null && _line.font == CoopUI.GameFont) return;
            _line = new GUIStyle(GUI.skin.label) { font = CoopUI.GameFont, fontSize = 22, wordWrap = true, richText = false };
            _line.normal.textColor = Color.white;
            _shadow = new GUIStyle(_line);
            _shadow.normal.textColor = new Color(0, 0, 0, 0.85f);
            _hint = new GUIStyle(_line) { fontSize = 18 };
            _hint.normal.textColor = new Color(1f, 0.93f, 0.75f, 0.9f);
            _field = new GUIStyle(GUI.skin.textField) { font = CoopUI.GameFont, fontSize = 24, richText = false, padding = new RectOffset(10, 10, 6, 6) };
            _panelTex = MakeTex(new Color(0.17f, 0.12f, 0.09f, 0.75f));
            _bubbleTex = MakeRoundedTex(BubbleRadius, BubbleFill, BubbleEdge, BubbleEdgeWidth);
            _tailTex = MakeTailTex(TailWidth, TailHeight, BubbleFill, BubbleEdge, BubbleEdgeWidth);
            _bubble = new GUIStyle(GUI.skin.label)
            {
                font = CoopUI.GameFont, fontSize = 22, wordWrap = true, richText = false,
                alignment = TextAnchor.MiddleCenter, padding = new RectOffset(18, 18, 8, 8),
                // 9-slice: the rounded corners keep their shape at any bubble size
                border = new RectOffset(BubbleRadius, BubbleRadius, BubbleRadius, BubbleRadius),
                normal = { background = _bubbleTex, textColor = new Color(0.2f, 0.13f, 0.08f) },
            };
        }

        private const int BubbleRadius = 18;
        private const float BubbleEdgeWidth = 2.5f;
        private const int TailWidth = 22, TailHeight = 12;
        private static readonly Color BubbleFill = new Color(1f, 0.97f, 0.9f, 0.96f);
        private static readonly Color BubbleEdge = new Color(0.55f, 0.43f, 0.29f, 1f); // same wood brown as the panels

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        /// <summary>Anti-aliased rounded rectangle with an outline, meant for 9-slicing with border = radius.</summary>
        private static Texture2D MakeRoundedTex(int radius, Color fill, Color edge, float edgeWidth)
        {
            int size = radius * 2 + 2;
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
            };
            float half = size / 2f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                // signed distance to a rounded box filling the texture (negative = inside)
                float px = Mathf.Abs(x + 0.5f - half) - (half - radius);
                float py = Mathf.Abs(y + 0.5f - half) - (half - radius);
                float outside = new Vector2(Mathf.Max(px, 0), Mathf.Max(py, 0)).magnitude + Mathf.Min(Mathf.Max(px, py), 0);
                float d = outside - radius;

                float coverage = Mathf.Clamp01(0.5f - d);                 // inside the outer edge
                float edgeMix = Mathf.Clamp01(d + edgeWidth + 0.5f);       // 1 near the edge, 0 deeper inside
                Color c = Color.Lerp(fill, edge, edgeMix);
                c.a *= coverage;
                t.SetPixel(x, y, c);
            }
            t.Apply();
            return t;
        }

        /// <summary>Small downward triangle (the bubble's "tail") with outlined sides and an open top.</summary>
        private static Texture2D MakeTailTex(int w, int h, Color fill, Color edge, float edgeWidth)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
            };
            float slope = (w / 2f) / h;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // texture y=0 is the bottom (tip); the triangle widens towards the top
                float fy = y + 0.5f;
                float halfWidth = fy * slope;
                float dx = Mathf.Abs(x + 0.5f - w / 2f);
                float d = (dx - halfWidth) / Mathf.Sqrt(1 + slope * slope); // distance to a slanted side
                float coverage = Mathf.Clamp01(0.5f - d);
                float edgeMix = Mathf.Clamp01(d + edgeWidth + 0.5f);
                Color c = Color.Lerp(fill, edge, edgeMix);
                c.a *= coverage;
                t.SetPixel(x, y, c);
            }
            t.Apply();
            return t;
        }

        private void OnGUI()
        {
            if (!ChatAvailable && !_typing && _lines.Count == 0) return;
            EnsureStyles();
            GUI.depth = -900;

            DrawBubbles(); // world-space, unscaled screen coordinates

            float scale = Screen.height / RefHeight * DisplaySettings.UiScale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            _vh = Screen.height / scale; // virtual screen height after UI scaling

            if (_typing) HandleTypingKeys();
            DrawLog();
            if (_typing) DrawInput();
        }

        private void HandleTypingKeys()
        {
            var e = Event.current;
            if (e.type != EventType.KeyDown) return;
            if ((e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && Time.frameCount != _openedFrame)
            {
                string text = _input;
                Close();
                Send(text);
                e.Use();
            }
            else if (e.keyCode == KeyCode.Escape)
            {
                Close();
                e.Use();
            }
        }

        private void DrawLog()
        {
            const float x = 24, width = 620, lineH = 30;
            float bottom = _vh - (_typing ? 290 : 270);

            // which lines to show: all recent while typing, otherwise only fresh ones
            var show = new List<Line>();
            for (int i = _lines.Count - 1; i >= 0 && show.Count < VisibleLines; i--)
            {
                var l = _lines[i];
                if (_typing || Time.unscaledTime - l.Time < LineLifetime) show.Add(l);
            }
            if (show.Count == 0) return;

            float height = show.Count * lineH + 12;
            if (_typing) GUI.DrawTexture(new Rect(x - 8, bottom - height, width + 16, height + 6), _panelTex);

            float y = bottom - lineH - 6;
            foreach (var l in show)
            {
                float age = Time.unscaledTime - l.Time;
                float alpha = _typing ? 1f : Mathf.Clamp01((LineLifetime - age) / 2f);
                string text = l.System ? "• " + l.Text : $"{l.Who}: {l.Text}";
                Color c = l.System ? new Color(0.75f, 0.9f, 1f) : l.Mine ? new Color(1f, 0.93f, 0.6f) : Color.white;

                var rect = new Rect(x, y, width, lineH);
                _shadow.normal.textColor = new Color(0, 0, 0, 0.85f * alpha);
                GUI.Label(new Rect(rect.x + 2, rect.y + 2, rect.width, rect.height), text, _shadow);
                _line.normal.textColor = new Color(c.r, c.g, c.b, alpha);
                GUI.Label(rect, text, _line);
                y -= lineH;
            }
        }

        private void DrawInput()
        {
            var rect = new Rect(16, _vh - 282, 640, 44);
            GUI.SetNextControlName(InputControl);
            _input = GUI.TextField(rect, _input ?? "", MaxLength, _field);
            if (_focusPending)
            {
                GUI.FocusControl(InputControl);
                _focusPending = false;
                _caretPending = _input.Length > 0;
            }
            else if (_caretPending && Event.current.type == EventType.Repaint)
            {
                // opened with "/" already typed: the caret goes after it (focusing selects the whole text)
                if (GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor te) { te.text = _input; te.MoveTextEnd(); }
                _caretPending = false;
            }
            GUI.Label(new Rect(rect.x + 4, rect.yMax + 2, 640, 24), Lang.T("Enter = ส่ง   ·   Esc = ยกเลิก", "Enter = send   ·   Esc = cancel"), _hint);
        }

        private void DrawBubbles()
        {
            if (PlayerSync.GameUiCovering) return; // a game panel is open: don't draw over it
            if (_bubbles.Count == 0) return;
            var cam = Camera.main;
            if (cam == null) return;
            float scale = Screen.height / RefHeight * DisplaySettings.UiScale;
            _bubble.fontSize = Mathf.RoundToInt(22 * scale);

            var s = CoopSession.Instance;
            ulong me = s != null && s.SteamReady ? s.Me.m_SteamID : 0;
            List<ulong> expired = null;
            foreach (var kv in _bubbles)
            {
                if (Time.unscaledTime > kv.Value.until) { (expired ??= new List<ulong>()).Add(kv.Key); continue; }

                Vector3 head;
                if (kv.Key == me) { if (!PlayerSync.TryGetLocalHead(out head)) continue; }
                else if (PlayerSync.Instance == null || !PlayerSync.Instance.TryGetAvatarHead(kv.Key, out head)) continue;

                Vector3 sp = cam.WorldToScreenPoint(head);
                if (sp.z < 0) continue;
                var content = new GUIContent(kv.Value.text);
                float w = Mathf.Min(_bubble.CalcSize(content).x, 380 * scale);
                float h = _bubble.CalcHeight(content, w);
                // above the name tag (tag is ~1.6 x 22 px tall above the head), leaving room for the tail
                var rect = new Rect(sp.x - w / 2, Screen.height - sp.y - h - (40 + TailHeight) * scale, w, h);
                GUI.Label(rect, content, _bubble);
                // tail pointing down at the speaker; overlaps the bubble's bottom edge so they read as one shape
                float tw = TailWidth * scale, th = TailHeight * scale;
                GUI.DrawTexture(new Rect(rect.center.x - tw / 2, rect.yMax - BubbleEdgeWidth - 1, tw, th), _tailTex);
            }
            if (expired != null) foreach (var id in expired) _bubbles.Remove(id);
        }
    }

    /// <summary>
    /// The game reads almost every binding through InputSaveManager.GetKey("left"/"jump"/...); returning
    /// KeyCode.None while the chat box is open stops movement, attacks and hotkeys. The game uses the same
    /// trick itself while its name-entry panel is open.
    /// </summary>
    [HarmonyPatch(typeof(InputSaveManager), nameof(InputSaveManager.GetKey))]
    internal static class ChatBlocksGameKeysPatch
    {
        private static void Postfix(ref KeyCode __result)
        {
            if (CoopChat.BlockGameKeys) __result = KeyCode.None;
        }
    }
}
