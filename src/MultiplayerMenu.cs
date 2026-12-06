using System;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace SanthaiCoop
{
    /// <summary>
    /// Adds a "Multiplayer" button on the main menu's front page, under the play button, plus a settings panel to
    /// open / close your world, invite friends and change host options.
    /// </summary>
    internal class MultiplayerMenu : MonoBehaviour
    {
        private const string ButtonName = "Button(Multiplayer)";
        private const string PanelName = "SanthaiCoop.MultiplayerPanel";

        private GameObject _template;   // the game's button we copy the look from
        private Canvas _canvas;
        private Font _font;
        private GameObject _panel;

        private Text _status, _hostButtonText, _maxPlayersText, _privacyText, _commandsText, _players;
        private Button _inviteButton;
        private Text _guestHint;
        // Host settings rows (hidden for a friend in someone else's lobby) and the friend's own rows.
        private readonly System.Collections.Generic.List<GameObject> _hostOnly = new System.Collections.Generic.List<GameObject>();
        private readonly System.Collections.Generic.List<GameObject> _guestOnly = new System.Collections.Generic.List<GameObject>();
        private float _nextRefresh;

        // ------------------------------------------------------------------ injection

        /// <summary>Adds the Multiplayer button to the main menu's front page ("Welcome"), under the play button.</summary>
        public static void Inject(GUIMainmenu menu)
        {
            if (menu == null || menu.Page == null) return;
            GameObject welcome = Array.Find(menu.Page, p => p != null && p.name == "Welcome");
            if (welcome == null) { Plugin.Log.LogWarning("Main menu has no Welcome page; Multiplayer button not added."); return; }

            // Panel buttons copy the create-character page's "กลับ" button (plain wooden button with a text label).
            var creator = menu.GetComponentInChildren<GUICharacterCreator>(true) ?? FindObjectOfType<GUICharacterCreator>(true);
            Transform panelTemplate = creator != null ? (creator.transform.Find("Button(Back)") ?? creator.transform.Find("Button(Accept)")) : null;

            // The main-menu button copies the front page's own play button so it matches its neighbours.
            Transform play = menu.StartButton != null && menu.StartButton.transform.IsChildOf(welcome.transform)
                ? menu.StartButton.transform : null;
            if (play == null)
            {
                var b = welcome.GetComponentInChildren<Button>(true);
                play = b != null ? b.transform : null;
            }
            if (play == null || panelTemplate == null)
            {
                Plugin.Log.LogWarning("Main menu: no button to copy; Multiplayer button not added.");
                return;
            }

            Transform parent = play.parent;
            if (parent.Find(ButtonName) != null) return;

            GameObject button = CloneButton(play.gameObject, parent, "Multiplayer", out Font font);
            // Keep the play button's icon-less look: CloneButton already dropped non-text children.
            var rt = (RectTransform)button.transform;
            var src = (RectTransform)play;
            button.transform.SetSiblingIndex(play.GetSiblingIndex() + 1); // layout groups: right after "เริ่มเกม"
            if (parent.GetComponent<LayoutGroup>() == null)
            {
                // The front page stacks เริ่มเกม / ผู้สร้าง / ออก in one centred column (80 apart): slot in under
                // เริ่มเกม and push the buttons below it down one step.
                const float step = 80f;
                foreach (Transform sib in parent)
                {
                    if (sib == button.transform || sib == play || !(sib is RectTransform o) || o.GetComponent<Button>() == null) continue;
                    if (o.anchorMin == src.anchorMin && Mathf.Abs(o.anchoredPosition.x - src.anchoredPosition.x) < 1f &&
                        o.anchoredPosition.y < src.anchoredPosition.y)
                        o.anchoredPosition -= new Vector2(0f, step);
                }
                rt.anchoredPosition = src.anchoredPosition - new Vector2(0f, step);
            }
            button.SetActive(true);

            CoopUI.GameFont = font ?? panelTemplate.GetComponentInChildren<Text>(true)?.font;

            var mm = button.AddComponent<MultiplayerMenu>();
            mm._template = panelTemplate.gameObject;
            mm._font = CoopUI.GameFont;
            mm._canvas = welcome.GetComponentInParent<Canvas>(true).rootCanvas;
            button.GetComponent<Button>().onClick.AddListener(mm.TogglePanel);
            Plugin.Log.LogInfo($"Multiplayer button added to the main menu (under {play.name}).");
        }

        /// <summary>Copies a game button (sprite, hover effect, font) and strips its game behaviour.</summary>
        private static GameObject CloneButton(GameObject template, Transform parent, string label, out Font font)
        {
            GameObject clone = Instantiate(template, parent, false);
            clone.name = label == "Multiplayer" ? ButtonName : "Button(" + label + ")";

            var button = clone.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent(); // drop the game's persistent OpenPage listeners
            button.interactable = true;

            // Keep only the label: drop icon children some templates have (e.g. the ✓ on "ตกลง").
            for (int i = clone.transform.childCount - 1; i >= 0; i--)
            {
                var child = clone.transform.GetChild(i);
                if (child.GetComponent<Text>() == null) DestroyImmediate(child.gameObject);
            }

            font = null;
            foreach (var t in clone.GetComponentsInChildren<Text>(true))
            {
                // TextFromLanguage would overwrite our label with the game's localized text.
                foreach (var mb in t.GetComponents<MonoBehaviour>())
                    if (mb != null && mb.GetType().Name == "TextFromLanguage") DestroyImmediate(mb);
                t.text = label;
                font = t.font;
            }
            return clone;
        }

        // ------------------------------------------------------------------ panel

        private void TogglePanel()
        {
            if (_panel == null) BuildPanel();
            _panel.SetActive(!_panel.activeSelf);
            if (_panel.activeSelf)
            {
                _panel.transform.SetAsLastSibling();
                Refresh();
            }
        }

        private void OnDisable()
        {
            // Character screen closed (back / start game): hide the panel with it.
            if (_panel != null) _panel.SetActive(false);
        }

        private void OnDestroy()
        {
            if (_panel != null) Destroy(_panel);
        }

        private void BuildPanel()
        {
            // Full-screen dimmer that also blocks clicks on the screen behind it.
            _panel = new GameObject(PanelName, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            var root = (RectTransform)_panel.transform;
            root.SetParent(_canvas.transform, false);
            Stretch(root);
            _panel.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0.6f);

            // Window
            var window = NewUI("Window", root);
            window.sizeDelta = new Vector2(980f, 700f);
            var bg = window.gameObject.AddComponent<Image>();
            bg.color = new Color(0.17f, 0.12f, 0.09f, 0.96f);   // dark wood, matches the game's popups
            var outline = window.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0.55f, 0.43f, 0.29f, 1f);
            outline.effectDistance = new Vector2(4f, -4f);

            AddText(window, "Multiplayer", 48, new Vector2(0, 300), new Vector2(900, 70), TextAnchor.MiddleCenter, new Color(1f, 0.93f, 0.75f));
            _status = AddText(window, "", 30, new Vector2(0, 235), new Vector2(900, 50), TextAnchor.MiddleCenter, Color.white);

            // Row 1: open / close world + invite
            var hostBtn = AddButton(window, "เปิดโลก", new Vector2(-215, 150), new Vector2(400, 76), OnHostClicked);
            _hostButtonText = hostBtn.GetComponentInChildren<Text>();
            _inviteButton = AddButton(window, "เชิญเพื่อน (Steam)", new Vector2(215, 150), new Vector2(400, 76), OnInviteClicked);

            // Row 2: this world's settings (chosen on the create-world page, fixed per world)
            HostOnly(AddText(window, "ตั้งค่าโลก", 32, new Vector2(-230, 65), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white));
            _maxPlayersText = HostOnly(AddText(window, "", 26, new Vector2(215, 65), new Vector2(420, 60), TextAnchor.MiddleCenter, Color.white));

            // Row 3: who can join
            HostOnly(AddText(window, "ใครเข้าได้", 32, new Vector2(-230, -15), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white));
            _privacyText = HostOnly(AddButton(window, "", new Vector2(215, -15), new Vector2(400, 70), OnPrivacyClicked)).GetComponentInChildren<Text>();

            // Row 4: allow chat commands (/tp) for friends  (money mode is chosen on the create-world page)
            HostOnly(AddText(window, "อนุญาตคำสั่ง (/tp วาร์ป)", 32, new Vector2(-230, -95), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white));
            _commandsText = HostOnly(AddButton(window, "", new Vector2(215, -95), new Vector2(400, 70), OnCommandsClicked)).GetComponentInChildren<Text>();

            // Row 5: join code. Host in a world: shows it (+ copy). Not in any world: type a friend's code.
            _codeRow = NewUI("CodeRow", window).gameObject;
            var codeRow = (RectTransform)_codeRow.transform;
            codeRow.sizeDelta = new Vector2(900, 80);
            codeRow.anchoredPosition = new Vector2(0, -175);
            _codeLabel = AddText(codeRow, "", 32, new Vector2(-230, 0), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white);
            _codeShown = AddText(codeRow, "", 40, new Vector2(60, 0), new Vector2(320, 60), TextAnchor.MiddleCenter, new Color(1f, 0.93f, 0.55f));
            _codeCopy = AddButton(codeRow, "คัดลอก", new Vector2(330, 0), new Vector2(180, 70), OnCopyCode);
            _codeInput = AddInput(codeRow, new Vector2(60, 0), new Vector2(320, 64), "XXX-XXX-XXX");
            _codeJoin = AddButton(codeRow, "เข้าด้วยโค้ด", new Vector2(345, 0), new Vector2(210, 70), OnJoinCode);
            _lastEvent = AddText(window, "", 24, new Vector2(0, -222), new Vector2(900, 34), TextAnchor.MiddleCenter, new Color(1f, 0.85f, 0.6f));

            // Friend in someone else's world: how to get in (own character, host's world).
            _guestHint = GuestOnly(AddText(window, "", 30, new Vector2(0, -20), new Vector2(880, 200), TextAnchor.MiddleCenter, Color.white));

            // Players
            _players = AddText(window, "", 24, new Vector2(0, -250), new Vector2(900, 60), TextAnchor.UpperLeft, new Color(0.9f, 0.9f, 0.85f));
            // Close
            AddButton(window, "เริ่มเกม", new Vector2(-150, -312), new Vector2(260, 70), OnStartClicked);
            AddButton(window, "ปิด", new Vector2(150, -312), new Vector2(260, 70), () => _panel.SetActive(false));

            _panel.SetActive(false);
        }

        private void Update()
        {
            if (_panel == null || !_panel.activeSelf) return;
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.25f;
            Refresh();
        }

        private void Refresh()
        {
            var s = CoopSession.Instance;
            if (s == null) return;

            if (!s.SteamReady) _status.text = "รอ Steam... (ต้องเปิดเกมผ่าน Steam)";
            else if (s.Busy) _status.text = "กำลังเชื่อมต่อ...";
            else if (!s.InLobby) _status.text = "ออฟไลน์ - ยังไม่ได้เปิดโลก";
            else if (s.IsHost) _status.text = $"เปิดโลกอยู่  ({s.PlayerCount}/{s.LobbyLimit} คน)  ·  {CoopFlow.Instance?.StatusLine(s)}";
            else _status.text = $"{CoopFlow.Instance?.StatusLine(s)}  ({s.PlayerCount}/{s.LobbyLimit} คน)";

            bool guest = s.InLobby && !s.IsHost;
            foreach (var go in _hostOnly) go.SetActive(!guest);
            foreach (var go in _guestOnly) go.SetActive(guest);
            if (guest)
            {
                string host = s.NameOf(s.HostId);
                bool ready = CoopFlow.CanStartCharacter(out _);
                bool hasChar = MpWorlds.GuestCharForLobby() != null;
                _guestHint.text = !ready || string.IsNullOrEmpty(MpWorlds.LobbyWorldUid)
                    ? $"รอ {host} เข้าโลก Multiplayer ก่อน...\n(อยากเล่นโลกตัวเอง ให้กด \"ออกจากโลกเพื่อน\")"
                    : hasChar
                        ? $"{host} อยู่ในโลกแล้ว - คุณมีตัวละครในโลกนี้อยู่แล้ว\nกด \"เริ่มเกม\" ด้านล่าง → \"เริ่มเกม\" เพื่อเข้าโลก\n(ตัวละครนี้เซฟอยู่ในโลกของ {host})"
                        : $"{host} อยู่ในโลกแล้ว - คุณยังไม่มีตัวละครในโลกนี้\nกด \"เริ่มเกม\" ด้านล่าง → \"สร้าง +\" สร้างตัวใหม่ → \"เริ่มเกม\"\n(ตัวละครจะเซฟอยู่ในโลกของ {host})";
            }

            _hostButtonText.text = !s.InLobby ? "เปิดโลก" : s.IsHost ? "ปิดโลก" : "ออกจากโลกเพื่อน";

            _codeRow.SetActive(!guest);
            bool hosting = s.InLobby && s.IsHost;
            _codeLabel.text = hosting ? "โค้ดเข้าร่วม" : "มีโค้ดจากเพื่อน?";
            _codeShown.gameObject.SetActive(hosting);
            _codeCopy.gameObject.SetActive(hosting);
            _codeInput.gameObject.SetActive(!s.InLobby);
            _codeJoin.gameObject.SetActive(!s.InLobby);
            if (hosting) _codeShown.text = string.IsNullOrEmpty(s.JoinCode) ? "..." : s.JoinCode;
            _codeJoin.interactable = s.SteamReady && !s.Busy;
            // Latest connection news (wrong code, version mismatch...) while not in a world.
            string last = s.Events.Count > 0 ? s.Events[s.Events.Count - 1] : "";
            int cut = last.IndexOf("] ");
            _lastEvent.text = s.InLobby ? "" : cut >= 0 ? last.Substring(cut + 2) : last;
            _inviteButton.interactable = s.InLobby;
            var w = MpWorlds.CurrentWorld;
            _maxPlayersText.text = w == null ? $"{s.MaxPlayers} คน (ตั้งตอนสร้างโลก)"
                : $"{w.MaxPlayers} คน · {(w.HouseNear ? "บ้านใกล้กัน" : "บ้านไกลกัน")} · {(w.SharedMoney ? "เงินร่วม" : "เงินแยก")}";
            _privacyText.text = s.FriendsCanJoin ? "เพื่อนทุกคน" : "เฉพาะคนที่เชิญ";
            _commandsText.text = Plugin.AllowCommands.Value ? "เปิด (เพื่อนใช้ /tp ได้)" : "ปิด";

            if (!s.InLobby) _players.text = "";
            else
            {
                var sb = new StringBuilder("ผู้เล่น: ").Append(s.NameOf(s.Me)).Append(" (คุณ)");
                foreach (var m in s.Members)
                    sb.Append("   ·   ").Append(s.NameOf(m)).Append(" - ").Append(CoopUI.PeerStatus(s, m));
                _players.text = sb.ToString();
            }
        }

        // ------------------------------------------------------------------ actions

        private void OnHostClicked()
        {
            var s = CoopSession.Instance;
            if (s == null || !s.SteamReady || s.Busy) return;
            if (s.InLobby) s.Leave(byUser: true);
            else s.Host();
            Refresh();
        }

        private T HostOnly<T>(T c) where T : Component { _hostOnly.Add(c.gameObject); return c; }
        private T GuestOnly<T>(T c) where T : Component { _guestOnly.Add(c.gameObject); return c; }

        private void OnInviteClicked() => CoopSession.Instance?.InviteFriends();

        private GameObject _codeRow;
        private Text _codeLabel, _codeShown, _lastEvent;
        private Button _codeCopy, _codeJoin;
        private InputField _codeInput;

        private void OnCopyCode()
        {
            var s = CoopSession.Instance;
            if (s == null || string.IsNullOrEmpty(s.JoinCode)) return;
            GUIUtility.systemCopyBuffer = s.JoinCode;
            s.Log("คัดลอกโค้ดแล้ว - ส่งให้เพื่อนกรอกในหน้า Multiplayer");
        }

        private void OnJoinCode()
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            if (!s.JoinByCode(_codeInput.text)) s.Log("โค้ดไม่ถูกต้อง (ต้องเป็นแบบ XXX-XXX-XXX)");
            Refresh();
        }

        /// <summary>A plain text box in the game's look (dark field, the game's font).</summary>
        private InputField AddInput(RectTransform parent, Vector2 pos, Vector2 size, string placeholder)
        {
            var rt = NewUI("Input", parent);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            var bg = rt.gameObject.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.06f, 0.05f, 1f);
            var outline = rt.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0.55f, 0.43f, 0.29f, 1f);
            var input = rt.gameObject.AddComponent<InputField>();

            var hint = AddText(rt, placeholder, 34, Vector2.zero, size - new Vector2(20, 0), TextAnchor.MiddleCenter, new Color(1f, 1f, 1f, 0.3f));
            var text = AddText(rt, "", 38, Vector2.zero, size - new Vector2(20, 0), TextAnchor.MiddleCenter, Color.white);
            text.supportRichText = false;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            input.textComponent = text;
            input.placeholder = hint;
            input.characterLimit = 19;
            input.targetGraphic = bg;
            input.onValidateInput += (string t, int i, char c) => char.IsLetterOrDigit(c) || c == '-' ? char.ToUpperInvariant(c) : ' ';
            return input;
        }

        private void ChangeMax(int delta)
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            s.SetMaxPlayers(s.MaxPlayers + delta);
            MpWorlds.SetCurrentWorldMaxPlayers(s.MaxPlayers);
            Refresh();
        }

        private void OnPrivacyClicked()
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            s.SetFriendsCanJoin(!s.FriendsCanJoin);
            Refresh();
        }

        private void OnCommandsClicked()
        {
            Plugin.AllowCommands.Value = !Plugin.AllowCommands.Value;
            Refresh();
        }

        /// <summary>Character page showing multiplayer worlds only (host: create/pick a world; friend: its character).</summary>
        private void OnStartClicked()
        {
            _panel.SetActive(false);
            MpWorlds.OpenMpStartPage();
        }

        // ------------------------------------------------------------------ UI helpers

        private Button AddButton(RectTransform parent, string label, Vector2 pos, Vector2 size, Action onClick)
        {
            GameObject go = CloneButton(_template, parent, label, out _);
            go.SetActive(true);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            var b = go.GetComponent<Button>();
            b.onClick.AddListener(() => onClick());
            return b;
        }

        private Text AddText(RectTransform parent, string text, int size, Vector2 pos, Vector2 box, TextAnchor align, Color color)
        {
            var rt = NewUI("Text", parent);
            rt.anchoredPosition = pos;
            rt.sizeDelta = box;
            var t = rt.gameObject.AddComponent<Text>();
            t.font = _font;
            t.fontSize = size;
            t.alignment = align;
            t.color = color;
            t.text = text;
            t.raycastTarget = false;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            return t;
        }

        private static RectTransform NewUI(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            return rt;
        }

        private static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }
    }
}
