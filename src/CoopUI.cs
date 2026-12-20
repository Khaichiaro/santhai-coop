using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// F8: read-only connection status (who is in the world, host, ping, log).
    /// Hosting and settings live on the in-game Multiplayer button (main menu, under เริ่มเกม).
    /// </summary>
    internal class CoopUI : MonoBehaviour
    {
        private bool _show;
        private Rect _window = new Rect(-1, 110, 460, 400); // x < 0: place at the right edge on first show
        private const int WindowId = 0x5A17C0;
        private const float ReferenceHeight = 1080f;

        /// <summary>The game's own font, so Thai Steam names render (IMGUI's default font has no Thai).</summary>
        internal static Font GameFont;
        private GUIStyle _label, _title, _windowStyle, _toggle, _button;
        private Texture2D _bg;

        private void Update()
        {
            if (Plugin.ToggleKey.Value.IsDown()) _show = !_show;
        }

        private void EnsureStyles()
        {
            if (_label != null && (_label.font == GameFont || GameFont == null)) return;
            _label = new GUIStyle(GUI.skin.label) { font = GameFont, fontSize = 18, wordWrap = true };
            _title = new GUIStyle(_label) { fontSize = 20, fontStyle = FontStyle.Bold };
            _toggle = new GUIStyle(GUI.skin.toggle) { font = GameFont, fontSize = 18 };
            _button = new GUIStyle(GUI.skin.button) { font = GameFont, fontSize = 16 };

            // Solid dark-wood background: the default IMGUI window is see-through.
            if (_bg == null)
            {
                _bg = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _bg.SetPixel(0, 0, new Color(0.17f, 0.12f, 0.09f, 0.97f));
                _bg.Apply();
            }
            _windowStyle = new GUIStyle(GUI.skin.window) { font = GameFont, fontSize = 20, padding = new RectOffset(14, 14, 34, 12) };
            _windowStyle.normal.background = _windowStyle.onNormal.background = _bg;
            _windowStyle.normal.textColor = _windowStyle.onNormal.textColor = new Color(1f, 0.93f, 0.75f);
        }

        private void OnGUI()
        {
            var s = CoopSession.Instance;
            if (s == null) return;
            EnsureStyles();

            // Draw in a 1080p-high virtual space so the window is readable on any resolution.
            float scale = Screen.height / ReferenceHeight * DisplaySettings.UiScale;
            float virtualWidth = Screen.width / scale;
            float virtualHeight = Screen.height / scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            GUI.depth = -1000;

            if (!_show)
            {
                if (s.InLobby)
                {
                    string text = s.IsHost
                        ? $"World open: {s.PlayerCount}/{s.LobbyLimit} players - code {s.JoinCode} - Shift+Tab to invite  ({Plugin.ToggleKey.Value})"
                        : $"Co-op: {s.PlayerCount}/{s.LobbyLimit} players  ({Plugin.ToggleKey.Value})";
                    GUI.Label(new Rect(10, virtualHeight - 34, 800, 30), text, _label);
                }
                return;
            }

            if (_window.x < 0) _window.x = virtualWidth - _window.width - 20;
            _window = GUILayout.Window(WindowId, _window, DrawWindow, $"Santhai Co-op {Plugin.Version} - status", _windowStyle);
        }

        private void DrawWindow(int id)
        {
            var s = CoopSession.Instance;

            if (!s.SteamReady)
                GUILayout.Label("Steam: waiting... (launch the game from Steam)", _label);
            else if (!s.InLobby)
                GUILayout.Label(s.Busy ? "Opening world..." : Lang.T("ออฟไลน์ เปิดโลกได้ที่ปุ่ม Multiplayer ในหน้าแรก (ใต้ปุ่มเริ่มเกม)", "Offline. Open your world with the Multiplayer button on the front page (under Start)."), _label);
            else
            {
                GUILayout.Label(s.IsHost ? "Role: HOST (your world)" : $"Role: guest in {s.NameOf(s.HostId)}'s world", _title);
                GUILayout.Label($"Who can join: {(s.IsHost ? (s.FriendsCanJoin ? "any friend" : "invited only") : "-")}   Players: {s.PlayerCount}/{s.LobbyLimit}", _label);
                GUILayout.Label("World: " + (CoopFlow.Instance?.StatusLine(s) ?? ""), _label);
                GUILayout.Space(4);
                GUILayout.Label($"• {s.NameOf(s.Me)} (you){(s.IsHost ? " [host]" : "")}", _label);
                bool canWarp = CoopFlow.CanWarp(out _);
                foreach (var m in s.Members)
                {
                    string line = $"• {s.NameOf(m)}";
                    if (m == s.HostId) line += " [host]";
                    line += " - " + PeerStatus(s, m);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(line, _label);
                    if (canWarp && GUILayout.Button("Warp", _button, GUILayout.Width(80)))
                    {
                        string err = "not ready";
                        if (CoopFlow.Instance == null || !CoopFlow.Instance.WarpTo(m.m_SteamID, out err))
                            CoopChat.Instance?.System(Lang.T("วาร์ปไม่ได้: ", "Can't warp: ") + err);
                    }
                    GUILayout.EndHorizontal();
                }
                if (!s.IsHost)
                    GUILayout.Label(WorldSync.Instance != null && WorldSync.Instance.CommandsAllowed
                        ? "Commands: allowed (/tp, Warp button)" : "Commands: off (host can allow them)", _label);
                if (!s.IsHost && MonsterSync.PuppetMode)
                    GUILayout.Label($"Monsters from host shown here: {MonsterSync.Instance?.PuppetCount ?? 0}", _label);
            }

            GUILayout.Space(6);
            GUILayout.Label("Log:", _title);
            foreach (var e in s.Events) GUILayout.Label(e, _label);

            if (Plugin.DebugUnlocked.Value) // (/ilovekhaichiaro=true in chat)
            {
                GUILayout.Space(6);
                bool dbg = GUILayout.Toggle(Plugin.DebugMode.Value, Lang.T(" Debug mode (เงิน / เลเวล / แต้ม / อาชีพ)", " Debug mode (money / level / points / job)"), _toggle);
                if (dbg != Plugin.DebugMode.Value) Plugin.DebugMode.Value = dbg;
                bool echo = GUILayout.Toggle(Plugin.EchoTest.Value, " Test: show a copy of me (echo)", _toggle);
                if (echo != Plugin.EchoTest.Value) Plugin.EchoTest.Value = echo;
            }

            GUI.DragWindow();
        }

        internal static string PeerStatus(CoopSession s, Steamworks.CSteamID m)
        {
            if (!s.Peers.TryGetValue(m.m_SteamID, out var peer)) return "in lobby";
            if (!peer.HelloReceived) return "connecting...";
            if (s.IsStale(peer)) return "no response";
            if (peer.Protocol != Plugin.ProtocolVersion) return $"WRONG MOD VERSION ({peer.ModVersion})";
            return peer.RttMs >= 0 ? $"{peer.RttMs:0} ms" : "connected";
        }
    }
}
