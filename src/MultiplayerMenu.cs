using System;
using System.Collections.Generic;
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
            // (the Mods button is in the game's settings window, under คุณภาพ: see AddModsToOptions)
            try
            {
                string tidy = parent.GetComponent<LayoutGroup>() == null ? TidyColumn((RectTransform)play) : "laid out by the game";
                Plugin.Log.LogInfo($"Main menu column: {tidy}.");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Main menu column: {e.Message}"); }
        }

        /// <summary>
        /// The front page column (เริ่มเกม, Multiplayer, ผู้สร้าง, ออก) and the credit line. The game's version line
        /// ("Santhai x By ...", object GameInfo) stays where the game puts it: 100 units above the bottom of the screen;
        /// our credit line is a copy of it, hung just under it (a child, so it goes wherever the game's line goes).
        /// With two more buttons the column would run into the version line, so it moves up a little (there is room
        /// under the logo) and its gaps close a little.
        /// </summary>
        private static string TidyColumn(RectTransform play)
        {
            var col = new List<RectTransform>();
            foreach (Transform sib in play.parent)
                if (sib is RectTransform o && sib.gameObject.activeSelf && o.GetComponent<Button>() != null && o.anchorMin == play.anchorMin &&
                    Mathf.Abs(o.anchoredPosition.x - play.anchoredPosition.x) < 1f && o.anchoredPosition.y <= play.anchoredPosition.y + 0.5f)
                    col.Add(o);
            col.Sort((x, y) => y.anchoredPosition.y.CompareTo(x.anchoredPosition.y));
            var fit = play.gameObject.GetComponent<MenuColumn>() ?? play.gameObject.AddComponent<MenuColumn>();
            fit.Column = col; fit.TopY = play.anchoredPosition.y; fit.H = play.rect.height;
            fit.Line = FindVersionLine(play.parent);
            string credit = fit.Line != null ? AddCredit(fit.Line) : "version line not found, no credit line";
            // in a short window the column still reaches the bottom lines: those (the game's line, ours hangs from it)
            // are drawn behind the buttons (just before the first one; whatever the game draws before that stays behind)
            if (fit.Line != null && fit.Line.transform.parent == play.parent)
            {
                int first = int.MaxValue;
                foreach (var b in col) if (b != null) first = Mathf.Min(first, b.GetSiblingIndex());
                if (first != int.MaxValue && fit.Line.transform.GetSiblingIndex() > first)
                {
                    fit.Line.transform.SetSiblingIndex(first);
                    credit += ", drawn behind the buttons";
                }
            }
            // every other page's own copy of the version line (hidden pages too: their GameVersion hasn't started yet)
            int others = 0;
            foreach (var gv in Resources.FindObjectsOfTypeAll<GameVersion>())
            {
                if (gv == null || !gv.gameObject.scene.IsValid() || string.IsNullOrEmpty(gv.TextShow) ||
                    gv.TextShow.IndexOf(" By ", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var tx = gv.GetComponent<Text>();
                if (tx == null || tx == fit.Line) continue;
                string path = gv.name; for (var t = gv.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
                Plugin.Log.LogInfo($"Credit line: {AddCredit(tx)} ({path}{(gv.gameObject.activeInHierarchy ? "" : ", hidden now")})");
                others++;
            }
            return $"{col.Count} buttons; {fit.Place()}; {credit}; {others} more version line(s) on other pages";
        }

        /// <summary>The game's "Santhai 6.1e By ..." line (not the news box, which has " By " in it too).</summary>
        private static Graphic FindVersionLine(Transform under)
        {
            foreach (var g in under.GetComponentsInChildren<Graphic>(true))
            {
                string text = g is Text t ? t.text : g is TMPro.TMP_Text tm ? tm.text : null;
                if (!string.IsNullOrEmpty(text) && text.TrimStart().StartsWith("Santhai", StringComparison.OrdinalIgnoreCase) &&
                    text.IndexOf(" By ", StringComparison.OrdinalIgnoreCase) >= 0 && g.GetComponentInParent<Button>() == null)
                    return g;
            }
            return null;
        }

        internal const string CreditText = "Co-op Developed By Khaichiaro";
        /// <summary>From one line's middle to the next (share of the line's box: the box is taller than the letters).</summary>
        private const float LineStep = 0.85f;
        /// <summary>Where the loading screen's bottom line sits (its middle, share of the screen height); the front page
        /// puts its bottom line (ours) there too. Measured when a loading screen shows (always before the menu).</summary>
        internal static float BottomLineAt = -1f;

        /// <summary>A copy of the version line (same font, size, shadow) with our text, hung under it as its child.</summary>
        internal static string AddCredit(Graphic line)
        {
            try
            {
                if (line.transform.Find("SanthaiCoop Credit") != null) return "credit line there";
                var go = Instantiate(line.gameObject, line.transform, false);
                go.name = "SanthaiCoop Credit";
                // (only the text and its shadow: the game's own script on it would write the version back)
                foreach (var mb in go.GetComponents<MonoBehaviour>())
                    if (!(mb is Graphic) && !(mb is BaseMeshEffect)) DestroyImmediate(mb);
                foreach (Transform child in go.transform) Destroy(child.gameObject);
                var g = go.GetComponent<Graphic>();
                if (g is Text t) t.text = CreditText;
                else if (g is TMPro.TMP_Text tm) tm.text = CreditText;
                // the parent's bottom edge, a little overlapped (the line box is taller than the letters)
                var rt = (RectTransform)go.transform;
                float h = line.rectTransform.rect.height;
                rt.anchorMin = new Vector2(0f, 0f); rt.anchorMax = new Vector2(1f, 0f); rt.pivot = new Vector2(0.5f, 1f);
                rt.sizeDelta = new Vector2(0f, h); rt.anchoredPosition = new Vector2(0f, h * (1f - LineStep));
                rt.localScale = Vector3.one; rt.localRotation = Quaternion.identity;
                go.AddComponent<LinePair>();
                return "credit line added under it";
            }
            catch (Exception e) { return "credit line not added: " + e.Message; }
        }

        /// <summary>
        /// The game's version line with ours under it, put in the same place on every page that has one: ours (the
        /// bottom line) where the loading screen has the game's line, the game's line one line above it. The loading
        /// screen's place is measured the first time one shows (always before the menu: its line is the one with no
        /// room under it). Placed the first frame the page is on screen (before it is drawn) and again only if the
        /// screen size changes, always from the game's own place, so it never creeps or jitters.
        /// </summary>
        internal class LinePair : MonoBehaviour
        {
            private float _gameY = float.NaN;
            private Vector2 _size;
            private float _nextLift;
            // other texts of the page that were in the lines' way (the loading screen's "กำลังทำงาน..."): their own place
            private readonly Dictionary<RectTransform, float> _lifted = new Dictionary<RectTransform, float>();

            private void LateUpdate()
            {
                var root = transform.root as RectTransform;
                if (root == null) return;
                if (root.rect.size != _size)
                {
                    Plugin.Log.LogInfo($"Version and credit lines ({gameObject.scene.name}, {transform.parent.parent?.name}): {Place()}");
                    _nextLift = 0f;
                }
                // only the loading screens (other pages have buttons down there: their labels stay in them); they turn
                // their status text on later, so looked at twice a second (they're small)
                if (!gameObject.scene.name.StartsWith("loading") || Time.unscaledTime < _nextLift) return;
                _nextLift = Time.unscaledTime + 0.5f;
                string lifted = LiftOthers();
                if (lifted != null) Plugin.Log.LogInfo($"Version and credit lines ({gameObject.scene.name}): {lifted}");
            }

            /// <summary>
            /// Texts of this page in the way of the two lines (from the bottom of ours to the top of the game's) go up
            /// just above the game's line. Always from their own place, so nothing creeps.
            /// </summary>
            private string LiftOthers()
            {
                var credit = (RectTransform)transform;
                var line = credit.parent as RectTransform;
                var root = transform.root as RectTransform;
                if (line == null || root == null) return null;
                var r = new Vector3[4]; root.GetWorldCorners(r);
                float sh = r[1].y - r[0].y;
                if (sh < 1f) return null;
                var lc = new Vector3[4]; line.GetWorldCorners(lc);
                var cc = new Vector3[4]; credit.GetWorldCorners(cc);
                float lo = cc[0].y, hi = lc[1].y + sh * 0.006f;
                string note = null;
                var c = new Vector3[4];
                foreach (var go in gameObject.scene.GetRootGameObjects())
                {
                    if (!go.activeInHierarchy) continue;
                    foreach (var g in go.GetComponentsInChildren<Graphic>(false))
                    {
                        if (!(g is Text) && !(g is TMPro.TMP_Text)) continue;
                        var rt = g.rectTransform;
                        if (rt == line || rt.IsChildOf(line) || rt.parent == null) continue;
                        bool known = _lifted.TryGetValue(rt, out float own);
                        if (known) rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, own);
                        rt.GetWorldCorners(c);
                        if (c[0].y >= hi || c[1].y <= lo || c[0].y > r[0].y + sh * 0.3f) continue;
                        if (!known) _lifted[rt] = rt.anchoredPosition.y;
                        float up = (hi - c[0].y) / Mathf.Max(0.0001f, rt.parent.lossyScale.y);
                        rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, rt.anchoredPosition.y + up);
                        if (!known) note = (note == null ? "" : note + "; ") + $"{g.name} moved up {up:0} out of their way";
                    }
                }
                return note;
            }

            internal string Place()
            {
                var credit = (RectTransform)transform;
                var line = credit.parent as RectTransform;
                var root = transform.root as RectTransform;
                if (line == null || root == null) return "no canvas";
                _size = root.rect.size;
                if (float.IsNaN(_gameY)) _gameY = line.anchoredPosition.y;
                line.anchoredPosition = new Vector2(line.anchoredPosition.x, _gameY);
                var r = new Vector3[4]; root.GetWorldCorners(r);
                var lc = new Vector3[4]; line.GetWorldCorners(lc);
                var cc = new Vector3[4]; credit.GetWorldCorners(cc);
                float sh = r[1].y - r[0].y;
                if (sh < 1f) return "no screen yet";
                float lineMiddle = (lc[0].y + lc[1].y) * 0.5f;
                // the letters fill about the middle 60% of the box: no room under the game's line once ours would go off the screen
                if (BottomLineAt < 0f && cc[0].y + (cc[1].y - cc[0].y) * 0.2f < r[0].y)
                    BottomLineAt = (lineMiddle - r[0].y) / sh;
                float at = BottomLineAt > 0f && BottomLineAt < 0.2f ? BottomLineAt : 0.037f;
                float scale = Mathf.Max(0.0001f, line.lossyScale.y);
                float want = r[0].y + at * sh + line.rect.height * LineStep * scale;
                float move = (want - lineMiddle) / scale;
                line.anchoredPosition = new Vector2(line.anchoredPosition.x, _gameY + move);
                return $"ours {at * 100f:0.#}% up the screen, the game's line above it (moved {move:+0.#;-0.#;0})";
            }
        }

        /// <summary>
        /// Lays the column out: from the play button's own place, 80 apart; if the last button would cover the version
        /// line, the column moves up (at most MaxUp, the room under the logo) and the gaps close (down to 2) for the rest.
        /// Done once, and again only if the screen size changes (the version line is kept to the bottom of the screen,
        /// the buttons to its middle) - always from the same start, so it never creeps or jitters.
        /// </summary>
        private class MenuColumn : MonoBehaviour
        {
            internal List<RectTransform> Column;
            internal float TopY, H;
            internal Graphic Line;
            private const float MaxUp = 36f, Gap = 6f;
            private Vector2 _size;

            private void LateUpdate()
            {
                var root = transform.root as RectTransform;
                if (root == null) return;
                var size = root.rect.size;
                if (size == _size) return;
                string note = Place();
                Plugin.Log.LogInfo($"Main menu column for {size.x:0}x{size.y:0}: {note}");
            }

            internal string Place()
            {
                var root = transform.root as RectTransform;
                if (root != null) _size = root.rect.size;
                if (Column == null || Column.Count == 0) return "no column";
                string lines = PlaceLines();
                float step = Mathf.Clamp(H + 10f, 40f, 80f);
                Lay(step, 0f);
                float need = Need();
                if (need <= 0f) return $"{lines}; {step:0} apart";
                if (need > MaxUp && Column.Count > 1)
                {
                    step = Mathf.Max(H + 2f, step - (need - MaxUp) / (Column.Count - 1));
                    Lay(step, 0f);
                    need = Need();
                }
                float up = Mathf.Clamp(need, 0f, MaxUp);
                Lay(step, up);
                return $"{lines}; {step:0.#} apart, moved up {up:0.#} to clear the version line" + (need > MaxUp ? $" ({need - MaxUp:0.#} short)" : "");
            }

            /// <summary>The version line and ours first (the same place as on every page), then the buttons above them.</summary>
            private string PlaceLines()
            {
                var pair = Line != null ? Line.GetComponentInChildren<LinePair>(true) : null;
                return pair != null ? "lines: " + pair.Place() : "no credit line";
            }

            private void Lay(float step, float up)
            {
                for (int i = 0; i < Column.Count; i++)
                    if (Column[i] != null) Column[i].anchoredPosition = new Vector2(Column[i].anchoredPosition.x, TopY + up - i * step);
            }

            /// <summary>How far (in the column's own units) the last button has to go up to clear the version line.</summary>
            private float Need()
            {
                var last = Column[Column.Count - 1];
                if (Line == null || last == null) return 0f;
                var lc = new Vector3[4]; last.GetWorldCorners(lc);
                var vc = new Vector3[4]; Line.rectTransform.GetWorldCorners(vc);
                bool sideBySide = vc[2].x < lc[0].x || vc[0].x > lc[2].x;
                if (sideBySide) return 0f;
                float scale = Mathf.Max(0.0001f, last.lossyScale.y);
                return (vc[1].y - lc[0].y) / scale + Gap;
            }
        }

        /// <summary>
        /// A "Mods" button in the front page's settings window (the gear), under คุณภาพ: the Mods page (other mods,
        /// everyone's settings). A copy of the game's คุณภาพ button, one step under it (the same step as from ควบคุม).
        /// </summary>
        internal static void AddModsToOptions(GUIOptionMenu menu)
        {
            try
            {
                Transform quality = null, binding = null;
                foreach (var b in menu.GetComponentsInChildren<Button>(true))
                {
                    if (b.onClick.GetPersistentEventCount() == 0) continue;
                    string m = b.onClick.GetPersistentMethodName(0);
                    if (m == "OpenQualitySetting") quality = b.transform;
                    else if (b.name == "Button(Binding)") binding = b.transform;
                }
                if (quality == null) { Plugin.Log.LogWarning("Settings window: no Quality button found, no Mods button."); return; }
                if (quality.parent.Find("Button(Mods)") != null) return;
                GameObject mods = CloneButton(quality.gameObject, quality.parent, "Mods", out _);
                foreach (var mb in mods.GetComponents<MonoBehaviour>())
                    if (mb != null && mb.GetType().Name == "ToolTips") DestroyImmediate(mb); // (the คุณภาพ tip)
                mods.transform.SetSiblingIndex(quality.GetSiblingIndex() + 1);
                var q = (RectTransform)quality;
                float step = binding != null ? Mathf.Abs(((RectTransform)binding).anchoredPosition.y - q.anchoredPosition.y) : q.rect.height + 6f;
                if (step < q.rect.height) step = q.rect.height + 6f;
                ((RectTransform)mods.transform).anchoredPosition = q.anchoredPosition - new Vector2(0f, step);
                mods.SetActive(true);
                mods.GetComponent<Button>().onClick.AddListener(ModsWindow.Toggle);
                Plugin.Log.LogInfo($"Mods button added to the settings window (under Quality, {step:0} lower){ClearUnder(menu, (RectTransform)mods.transform)}.");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Settings window: Mods button not added: {e.Message}"); }
        }

        /// <summary>
        /// The game's slider just under คุณภาพ (จุดสนใจ, with its value): moved down until it clears the Mods button,
        /// but not into the window's ยกเลิก / ตกลง. The game places it every frame from its PositionIfDisable values,
        /// so those move.
        /// </summary>
        private static string ClearUnder(GUIOptionMenu menu, RectTransform mods)
        {
            const float GapPx = 8f;
            Rect Box(Transform root)
            {
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                var c = new Vector3[4];
                foreach (var g in root.GetComponentsInChildren<Graphic>(false))
                {
                    g.rectTransform.GetWorldCorners(c);
                    foreach (var p in c) { x0 = Mathf.Min(x0, p.x); x1 = Mathf.Max(x1, p.x); y0 = Mathf.Min(y0, p.y); y1 = Mathf.Max(y1, p.y); }
                }
                return x0 == float.MaxValue ? Rect.zero : Rect.MinMaxRect(x0, y0, x1, y1);
            }
            var m = Box(mods);
            // the lowest thing it may go down to: the top of the buttons under it (ยกเลิก / ตกลง)
            float floor = float.MinValue;
            foreach (var b in menu.GetComponentsInChildren<Button>(false))
            {
                if (b.transform == mods || b.transform.IsChildOf(mods)) continue;
                var r = Box(b.transform);
                if (r.yMax < m.yMin && r.xMax > m.xMin - 200f && r.xMin < m.xMax + 400f) floor = Mathf.Max(floor, r.yMax);
            }
            string moved = "";
            foreach (var sl in menu.GetComponentsInChildren<Slider>(false))
            {
                var rt = (RectTransform)sl.transform;
                var r = Box(rt);
                if (r.width <= 0f || !r.Overlaps(m)) continue;
                float down = r.yMax - (m.yMin - GapPx);
                if (floor > float.MinValue) down = Mathf.Min(down, r.yMin - (floor + GapPx));
                if (down <= 0f) continue;
                float scale = rt.parent != null ? Mathf.Max(0.0001f, rt.parent.lossyScale.y) : 1f;
                float d = down / scale;
                var pos = rt.GetComponent<PositionIfDisable>();
                if (pos != null && (pos.Self == null || pos.Self == rt))
                {
                    pos.PositionEnable.y -= d; pos.PositionDisable.y -= d;
                }
                rt.anchoredPosition -= new Vector2(0f, d);
                moved += $"; {sl.name} moved down {d:0} to clear it";
            }
            return moved;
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
            window.sizeDelta = new Vector2(980f, 920f);
            var bg = window.gameObject.AddComponent<Image>();
            bg.color = new Color(0.17f, 0.12f, 0.09f, 0.96f);   // dark wood, matches the game's popups
            var outline = window.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0.55f, 0.43f, 0.29f, 1f);
            outline.effectDistance = new Vector2(4f, -4f);

            AddText(window, "Multiplayer", 48, new Vector2(0, 410), new Vector2(900, 70), TextAnchor.MiddleCenter, new Color(1f, 0.93f, 0.75f));
            _status = AddText(window, "", 30, new Vector2(0, 345), new Vector2(900, 50), TextAnchor.MiddleCenter, Color.white);

            // Row 1: open / close world + invite
            var hostBtn = AddButton(window, "", new Vector2(-215, 260), new Vector2(400, 76), OnHostClicked);
            _hostButtonText = hostBtn.GetComponentInChildren<Text>();
            _inviteButton = Two(AddButton(window, "", new Vector2(215, 260), new Vector2(400, 76), OnInviteClicked), "เชิญเพื่อน (Steam)", "Invite friends (Steam)");

            // Row 2: this world's settings (chosen on the create-world page, fixed per world)
            HostOnly(Two(AddText(window, "", 32, new Vector2(-230, 175), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white), "ตั้งค่าโลก", "World settings"));
            _maxPlayersText = HostOnly(AddText(window, "", 26, new Vector2(215, 175), new Vector2(420, 60), TextAnchor.MiddleCenter, Color.white));

            // Row 3: who can join
            HostOnly(Two(AddText(window, "", 32, new Vector2(-230, 95), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white), "ใครเข้าได้", "Who can join"));
            _privacyText = HostOnly(AddButton(window, "", new Vector2(215, 95), new Vector2(400, 70), OnPrivacyClicked)).GetComponentInChildren<Text>();

            // Row 4: allow chat commands (/tp) for friends  (money mode is chosen on the create-world page)
            HostOnly(Two(AddText(window, "", 32, new Vector2(-230, 15), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white), "อนุญาตคำสั่ง (/tp วาร์ป)", "Allow commands (/tp warp)"));
            _commandsText = HostOnly(AddButton(window, "", new Vector2(215, 15), new Vector2(400, 70), OnCommandsClicked)).GetComponentInChildren<Text>();

            // Row 5: join code. Host in a world: shows it (+ copy). Not in any world: type a friend's code.
            _codeRow = NewUI("CodeRow", window).gameObject;
            var codeRow = (RectTransform)_codeRow.transform;
            codeRow.sizeDelta = new Vector2(900, 80);
            codeRow.anchoredPosition = new Vector2(0, -65);
            _codeLabel = AddText(codeRow, "", 32, new Vector2(-230, 0), new Vector2(420, 60), TextAnchor.MiddleLeft, Color.white);
            _codeShown = AddText(codeRow, "", 40, new Vector2(60, 0), new Vector2(320, 60), TextAnchor.MiddleCenter, new Color(1f, 0.93f, 0.55f));
            _codeCopy = Two(AddButton(codeRow, "", new Vector2(330, 0), new Vector2(180, 70), OnCopyCode), "คัดลอก", "Copy");
            _codeInput = AddInput(codeRow, new Vector2(60, 0), new Vector2(320, 64), "XXX-XXX-XXX");
            _codeJoin = Two(AddButton(codeRow, "", new Vector2(345, 0), new Vector2(210, 70), OnJoinCode), "เข้าด้วยโค้ด", "Join with code");
            _lastEvent = AddText(window, "", 24, new Vector2(0, -112), new Vector2(900, 34), TextAnchor.MiddleCenter, new Color(1f, 0.85f, 0.6f));

            // Friend in someone else's world: who is in it (Steam pictures + names).
            _faces = NewUI("Faces", window);
            _faces.sizeDelta = new Vector2(900, 220);

            // Players
            _players = AddText(window, "", 24, new Vector2(0, -360), new Vector2(900, 60), TextAnchor.UpperLeft, new Color(0.9f, 0.9f, 0.85f));
            // Close
            _startButton = Two(AddButton(window, "", new Vector2(-150, -422), new Vector2(260, 70), OnStartClicked), "เริ่มเกม", "Start");
            Two(AddButton(window, "", new Vector2(150, -422), new Vector2(260, 70), () => _panel.SetActive(false)), "ปิด", "Close");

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
            foreach (var f in _fixed) if (f.t != null) f.t.text = Lang.T(f.th, f.en);

            if (!s.SteamReady) _status.text = Lang.T("รอ Steam... (ต้องเปิดเกมผ่าน Steam)", "Waiting for Steam... (start the game from Steam)");
            else if (s.Busy) _status.text = Lang.T("กำลังเชื่อมต่อ...", "Connecting...");
            else if (!s.InLobby) _status.text = Lang.T("ออฟไลน์ - ยังไม่ได้เปิดโลก", "Offline. No world open");
            else if (s.IsHost) _status.text = Lang.T($"เปิดโลกอยู่  ({s.PlayerCount}/{s.LobbyLimit} คน)  ·  {CoopFlow.Instance?.StatusLine(s)}", $"World open  ({s.PlayerCount}/{s.LobbyLimit} players)  ·  {CoopFlow.Instance?.StatusLine(s)}");
            else _status.text = Lang.T($"{CoopFlow.Instance?.StatusLine(s)}  ({s.PlayerCount}/{s.LobbyLimit} คน)", $"{CoopFlow.Instance?.StatusLine(s)}  ({s.PlayerCount}/{s.LobbyLimit} players)");

            bool guest = s.InLobby && !s.IsHost;
            foreach (var go in _hostOnly) go.SetActive(!guest);
            foreach (var go in _guestOnly) go.SetActive(guest);
            // A friend starts only once the host is in the world.
            bool hostIn = !guest || (CoopFlow.CanStartCharacter(out _) && !string.IsNullOrEmpty(MpWorlds.LobbyWorldUid));
            _startButton.gameObject.SetActive(hostIn);
            // Who is in the world (Steam pictures): a friend has the middle free, the host shows them under its settings.
            _faces.gameObject.SetActive(s.InLobby);
            _faces.anchoredPosition = new Vector2(0, guest ? 40 : -190);
            if (s.InLobby) RefreshFaces(s);

            _hostButtonText.text = !s.InLobby ? Lang.T("เปิดโลก", "Open world") : s.IsHost ? Lang.T("ปิดโลก", "Close world") : Lang.T("ออกจากโลกเพื่อน", "Leave friend's world");

            _codeRow.SetActive(!guest);
            bool hosting = s.InLobby && s.IsHost;
            _codeLabel.text = hosting ? Lang.T("โค้ดเข้าร่วม", "Join code") : Lang.T("มีโค้ดจากเพื่อน?", "Have a code from a friend?");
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
            _maxPlayersText.text = w == null ? Lang.T($"{s.MaxPlayers} คน (ตั้งตอนสร้างโลก)", $"{s.MaxPlayers} players (set when the world was made)")
                : Lang.T($"{w.MaxPlayers} คน · {(w.HouseNear ? "บ้านใกล้กัน" : "บ้านไกลกัน")} · {(w.SharedMoney ? "เงินร่วม" : "เงินแยก")}",
                         $"{w.MaxPlayers} players · {(w.HouseNear ? "houses side by side" : "houses apart")} · {(w.SharedMoney ? "shared money" : "separate money")}");
            _privacyText.text = s.FriendsCanJoin ? Lang.T("เพื่อนทุกคน", "All friends") : Lang.T("เฉพาะคนที่เชิญ", "Invited only");
            _commandsText.text = Plugin.AllowCommands.Value ? Lang.T("เปิด (เพื่อนใช้ /tp ได้)", "On (friends can use /tp)") : Lang.T("ปิด", "Off");

            if (!s.InLobby) _players.text = "";
            else
            {
                var sb = new StringBuilder(Lang.T("ผู้เล่น: ", "Players: ")).Append(s.NameOf(s.Me)).Append(Lang.T(" (คุณ)", " (you)"));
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

        // ------------------------------------------------------------------ who is here (Steam pictures)

        private RectTransform _faces;
        private Button _startButton;
        private string _facesSig;
        private readonly System.Collections.Generic.Dictionary<ulong, Texture2D> _avatars = new System.Collections.Generic.Dictionary<ulong, Texture2D>();

        private void RefreshFaces(CoopSession s)
        {
            var ids = new System.Collections.Generic.List<Steamworks.CSteamID> { s.HostId };
            if (s.Me != s.HostId) ids.Add(s.Me);
            foreach (var m in s.Members) if (!ids.Contains(m)) ids.Add(m);
            var sig = new StringBuilder();
            foreach (var id in ids) sig.Append(id.m_SteamID).Append(Avatar(id) != null ? "+" : "-").Append(s.NameOf(id)).Append('|');
            if (sig.ToString() == _facesSig) return;
            _facesSig = sig.ToString();

            for (int i = _faces.childCount - 1; i >= 0; i--) Destroy(_faces.GetChild(i).gameObject);
            const float size = 110f, gap = 170f;
            float x0 = -(ids.Count - 1) * gap / 2f;
            for (int i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var frame = NewUI("Face", _faces);
                frame.sizeDelta = new Vector2(size + 8f, size + 8f);
                frame.anchoredPosition = new Vector2(x0 + i * gap, 30f);
                frame.gameObject.AddComponent<Image>().color = new Color(0.55f, 0.43f, 0.29f, 1f);
                var pic = NewUI("Picture", frame);
                pic.sizeDelta = new Vector2(size, size);
                var img = pic.gameObject.AddComponent<RawImage>();
                img.raycastTarget = false;
                var tex = Avatar(id);
                if (tex != null) img.texture = tex; else img.color = new Color(0.1f, 0.08f, 0.06f, 1f);
                string who = s.NameOf(id) + (id == s.HostId ? "\n(host)" : id == s.Me ? Lang.T("\n(คุณ)", "\n(you)") : "");
                AddText(_faces, who, 24, new Vector2(x0 + i * gap, -75f), new Vector2(gap - 10f, 60f), TextAnchor.UpperCenter, new Color(1f, 0.93f, 0.75f));
            }
        }

        /// <summary>The player's Steam picture (null until Steam has it; asked again on the next refresh).</summary>
        private Texture2D Avatar(Steamworks.CSteamID id)
        {
            if (_avatars.TryGetValue(id.m_SteamID, out var have) && have != null) return have;
            try
            {
                int h = Steamworks.SteamFriends.GetLargeFriendAvatar(id);
                if (h <= 0) { Steamworks.SteamFriends.RequestUserInformation(id, false); return null; }
                if (!Steamworks.SteamUtils.GetImageSize(h, out uint w, out uint hh) || w == 0 || hh == 0) return null;
                var raw = new byte[w * hh * 4];
                if (!Steamworks.SteamUtils.GetImageRGBA(h, raw, raw.Length)) return null;
                // Steam gives rows top first; a texture starts at the bottom.
                var flip = new byte[raw.Length];
                int row = (int)w * 4;
                for (int y = 0; y < hh; y++) Buffer.BlockCopy(raw, y * row, flip, ((int)hh - 1 - y) * row, row);
                var tex = new Texture2D((int)w, (int)hh, TextureFormat.RGBA32, false);
                tex.LoadRawTextureData(flip);
                tex.Apply();
                _avatars[id.m_SteamID] = tex;
                return tex;
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Steam picture: {e.Message}"); return null; }
        }

        private T HostOnly<T>(T c) where T : Component { _hostOnly.Add(c.gameObject); return c; }

        /// <summary>Labels that never change but follow the game's language (set again on every refresh).</summary>
        private readonly List<(Text t, string th, string en)> _fixed = new List<(Text t, string th, string en)>();
        private Text Two(Text t, string th, string en) { _fixed.Add((t, th, en)); t.text = Lang.T(th, en); return t; }
        private Button Two(Button b, string th, string en) { Two(b.GetComponentInChildren<Text>(), th, en); return b; }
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
            s.Log(Lang.T("คัดลอกโค้ดแล้ว - ส่งให้เพื่อนกรอกในหน้า Multiplayer", "Code copied. Send it to your friend to enter on the Multiplayer page"));
        }

        private void OnJoinCode()
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            if (!s.JoinByCode(_codeInput.text)) s.Log(Lang.T("โค้ดไม่ถูกต้อง (ต้องเป็นแบบ XXX-XXX-XXX)", "Wrong code (it looks like XXX-XXX-XXX)"));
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
