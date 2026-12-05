using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>Plain IMGUI window (F8). English labels: the default IMGUI font may not have Thai glyphs.</summary>
    internal class CoopUI : MonoBehaviour
    {
        private bool _show;
        private Rect _window = new Rect(20, 20, 380, 420);
        private const int WindowId = 0x5A17C0;

        private void Update()
        {
            if (Plugin.ToggleKey.Value.IsDown()) _show = !_show;
        }

        private void OnGUI()
        {
            var s = CoopSession.Instance;
            if (s == null) return;

            if (!_show)
            {
                if (s.InLobby)
                {
                    string role = s.IsHost ? "Hosting" : "Co-op";
                    GUI.Label(new Rect(10, Screen.height - 28, 400, 24),
                        $"{role}: {s.Members.Count + 1}/{Plugin.MaxPlayers} players  ({Plugin.ToggleKey.Value})");
                }
                return;
            }

            _window = GUILayout.Window(WindowId, _window, DrawWindow, $"Santhai Co-op {Plugin.Version}");
        }

        private void DrawWindow(int id)
        {
            var s = CoopSession.Instance;

            if (!s.SteamReady)
            {
                GUILayout.Label("Waiting for Steam... (launch the game from Steam)");
            }
            else if (!s.InLobby)
            {
                GUILayout.Label("Not in a co-op game.");
                GUI.enabled = !s.Busy;
                if (GUILayout.Button(s.Busy ? "Working..." : "Host a game (friends only)", GUILayout.Height(32)))
                    s.Host();
                GUI.enabled = true;
                GUILayout.Label("To join: accept a friend's Steam invite, or right-click them in\nthe Steam friends list -> Join Game.");
            }
            else
            {
                GUILayout.Label(s.IsHost ? "You are the HOST" : $"Host: {s.NameOf(s.HostId)}");
                GUILayout.BeginHorizontal();
                if (s.IsHost && GUILayout.Button("Invite friends", GUILayout.Height(28))) s.InviteFriends();
                if (GUILayout.Button(s.IsHost ? "Close game" : "Leave", GUILayout.Height(28))) s.Leave();
                GUILayout.EndHorizontal();

                GUILayout.Space(6);
                GUILayout.Label($"Players ({s.Members.Count + 1}/{Plugin.MaxPlayers}):");
                GUILayout.Label($"  • {s.NameOf(s.Me)} (you)");
                foreach (var m in s.Members)
                {
                    string line = $"  • {s.NameOf(m)}";
                    if (m == s.HostId) line += " [host]";
                    if (s.Peers.TryGetValue(m.m_SteamID, out var peer))
                    {
                        if (!peer.HelloReceived) line += " - connecting...";
                        else if (s.IsStale(peer)) line += " - no response";
                        else if (peer.Protocol != Plugin.ProtocolVersion) line += $" - WRONG MOD VERSION ({peer.ModVersion})";
                        else line += peer.RttMs >= 0 ? $" - {peer.RttMs:0} ms" : " - connected";
                    }
                    GUILayout.Label(line);
                }
            }

            GUILayout.Space(6);
            GUILayout.Label("Log:");
            foreach (var e in s.Events) GUILayout.Label(e);

            GUI.DragWindow();
        }
    }
}
