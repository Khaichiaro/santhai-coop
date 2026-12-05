using System;
using System.Collections.Generic;
using System.Diagnostics;
using Steamworks;
using UnityEngine;

namespace SanthaiCoop
{
    internal class Peer
    {
        public CSteamID Id;
        public string Name;
        public bool HelloReceived;
        public int Protocol;
        public string ModVersion;
        public double RttMs = -1;
        public float LastHeard;
    }

    /// <summary>
    /// Step 1 of co-op: a friends-only Steam lobby the host opens and friends join via the Steam invite
    /// or "Join Game", plus a P2P link (star topology: clients talk only to the host) verified with ping.
    /// No game state is shared yet.
    /// </summary>
    internal class CoopSession : MonoBehaviour
    {
        public static CoopSession Instance { get; private set; }

        public bool SteamReady { get; private set; }
        public CSteamID Lobby { get; private set; } = CSteamID.Nil;
        public CSteamID HostId { get; private set; } = CSteamID.Nil;
        public CSteamID Me { get; private set; } = CSteamID.Nil;
        public bool InLobby => Lobby.IsValid();
        public bool IsHost => InLobby && HostId == Me;
        public bool Busy { get; private set; }

        /// <summary>Everyone in the lobby except us (for display).</summary>
        public readonly List<CSteamID> Members = new List<CSteamID>();
        /// <summary>Who we have a network link with: host = every client, client = only the host.</summary>
        public readonly Dictionary<ulong, Peer> Peers = new Dictionary<ulong, Peer>();
        public readonly List<string> Events = new List<string>();

        private const string LobbyKeyMod = "santhai_coop";
        private const float PingInterval = 2f;
        private const float PeerTimeout = 15f;

        private Callback<GameLobbyJoinRequested_t> _joinRequested;
        private Callback<LobbyEnter_t> _lobbyEnter;
        private Callback<LobbyChatUpdate_t> _lobbyChatUpdate;
        private Callback<SteamNetworkingMessagesSessionRequest_t> _sessionRequest;
        private CallResult<LobbyCreated_t> _lobbyCreated;

        private float _nextSteamCheck;
        private float _nextPing;
        private bool _quitting;

        private void Awake() => Instance = this;

        private void Update()
        {
            if (!SteamReady)
            {
                if (Time.unscaledTime >= _nextSteamCheck)
                {
                    _nextSteamCheck = Time.unscaledTime + 1f;
                    TryInitSteam();
                }
                return;
            }

            if (!InLobby) return;

            SteamTransport.Poll(OnMessage);

            if (Time.unscaledTime >= _nextPing)
            {
                _nextPing = Time.unscaledTime + PingInterval;
                long now = Stopwatch.GetTimestamp();
                foreach (var peer in Peers.Values)
                {
                    SteamTransport.Send(peer.Id, Protocol.Ping(now), 9, reliable: false);
                    if (!peer.HelloReceived) SendHello(peer.Id); // keep knocking until they answer
                }
            }
        }

        // ---------------------------------------------------------------- Steam setup

        private void TryInitSteam()
        {
            // Wait for the game's own SteamManager (it calls SteamAPI.Init and pumps RunCallbacks every frame).
            // Checking FindObjectOfType first avoids SteamManager.Instance creating a stray instance.
            if (FindObjectOfType<SteamManager>() == null || !SteamManager.Initialized) return;

            try
            {
                Me = SteamUser.GetSteamID();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Steam not usable yet: {e.Message}");
                return;
            }

            _joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnJoinRequested);
            _lobbyEnter = Callback<LobbyEnter_t>.Create(OnLobbyEnter);
            _lobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _sessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            _lobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);

            SteamReady = true;
            AddEvent($"Steam ready: {SteamFriends.GetPersonaName()}");

            // Launched by Steam from an invite while the game was closed: "+connect_lobby <id>".
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong id))
                {
                    AddEvent("Joining lobby from launch invite...");
                    Join(new CSteamID(id));
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- public actions

        public void Host()
        {
            if (!SteamReady || InLobby || Busy) return;
            Busy = true;
            AddEvent("Creating lobby...");
            SteamAPICall_t call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Plugin.MaxPlayers);
            _lobbyCreated.Set(call);
        }

        public void Join(CSteamID lobby)
        {
            if (!SteamReady || Busy) return;
            if (InLobby) Leave("switching lobby");
            Busy = true;
            SteamMatchmaking.JoinLobby(lobby);
        }

        public void InviteFriends()
        {
            if (InLobby) SteamFriends.ActivateGameOverlayInviteDialog(Lobby);
        }

        public void Leave(string reason = "left")
        {
            if (!InLobby) return;
            foreach (var peer in Peers.Values) SteamTransport.Close(peer.Id);
            SteamMatchmaking.LeaveLobby(Lobby);
            Peers.Clear();
            Members.Clear();
            Lobby = CSteamID.Nil;
            HostId = CSteamID.Nil;
            Busy = false;
            AddEvent($"Left lobby ({reason})");
        }

        // ---------------------------------------------------------------- Steam callbacks

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                Busy = false;
                AddEvent($"Could not create lobby: {(ioFailure ? "IO failure" : result.m_eResult.ToString())}");
                return;
            }
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(lobby, LobbyKeyMod, Plugin.ProtocolVersion.ToString());
            SteamMatchmaking.SetLobbyData(lobby, "mod_version", Plugin.Version);
            SteamMatchmaking.SetLobbyData(lobby, "host_name", SteamFriends.GetPersonaName());
            // LobbyEnter_t follows automatically for the creator.
        }

        private void OnJoinRequested(GameLobbyJoinRequested_t data)
        {
            AddEvent($"Joining {SteamFriends.GetFriendPersonaName(data.m_steamIDFriend)}'s game...");
            Join(data.m_steamIDLobby);
        }

        private void OnLobbyEnter(LobbyEnter_t data)
        {
            Busy = false;
            var lobby = new CSteamID(data.m_ulSteamIDLobby);
            var response = (EChatRoomEnterResponse)data.m_EChatRoomEnterResponse;
            if (response != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                AddEvent($"Could not join lobby: {response}");
                return;
            }

            var owner = SteamMatchmaking.GetLobbyOwner(lobby);
            if (owner != Me)
            {
                string theirs = SteamMatchmaking.GetLobbyData(lobby, LobbyKeyMod);
                if (theirs != Plugin.ProtocolVersion.ToString())
                {
                    SteamMatchmaking.LeaveLobby(lobby);
                    string ver = SteamMatchmaking.GetLobbyData(lobby, "mod_version");
                    AddEvent(string.IsNullOrEmpty(theirs)
                        ? "That lobby is not a Santhai Co-op lobby."
                        : $"Mod version mismatch: host has {ver}, you have {Plugin.Version}. Update so both match.");
                    return;
                }
            }

            Lobby = lobby;
            HostId = owner;
            AddEvent(IsHost ? "Hosting. Use 'Invite friends' or friends can Join Game from Steam."
                            : $"Joined {SteamFriends.GetFriendPersonaName(owner)}'s game.");
            RefreshMembers();
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t data)
        {
            if (!InLobby || data.m_ulSteamIDLobby != Lobby.m_SteamID) return;
            var who = new CSteamID(data.m_ulSteamIDUserChanged);
            var change = (EChatMemberStateChange)data.m_rgfChatMemberStateChange;
            string name = SteamFriends.GetFriendPersonaName(who);

            if ((change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
                AddEvent($"{name} joined");
            else
                AddEvent($"{name} left");

            if (who == HostId && !IsHost && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) == 0)
            {
                Leave("host closed the game");
                return;
            }
            RefreshMembers();
        }

        private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t data)
        {
            CSteamID who = data.m_identityRemote.GetSteamID();
            // Only talk to people in our lobby, and in a star: clients only accept the host.
            bool allowed = InLobby && IsLobbyMember(who) && (IsHost || who == HostId);
            if (allowed) SteamTransport.Accept(who);
            else Plugin.Log.LogWarning($"Rejected P2P session from {who}");
        }

        // ---------------------------------------------------------------- networking

        private void OnMessage(CSteamID from, byte[] data)
        {
            if (data.Length == 0 || !Peers.TryGetValue(from.m_SteamID, out var peer)) return;
            peer.LastHeard = Time.unscaledTime;

            switch ((MsgType)data[0])
            {
                case MsgType.Hello:
                    Protocol.ReadHello(data, out int proto, out string ver);
                    bool first = !peer.HelloReceived;
                    peer.HelloReceived = true;
                    peer.Protocol = proto;
                    peer.ModVersion = ver;
                    if (first)
                    {
                        AddEvent(proto == Plugin.ProtocolVersion
                            ? $"Connected to {peer.Name} (mod {ver})"
                            : $"{peer.Name} has a different mod version ({ver})");
                        SendHello(from);
                    }
                    break;

                case MsgType.Ping:
                    SteamTransport.Send(from, Protocol.Pong(Protocol.ReadLong(data)), 9, reliable: false);
                    break;

                case MsgType.Pong:
                    long sent = Protocol.ReadLong(data);
                    peer.RttMs = (Stopwatch.GetTimestamp() - sent) * 1000.0 / Stopwatch.Frequency;
                    break;
            }
        }

        private void SendHello(CSteamID to)
        {
            byte[] hello = Protocol.Hello();
            SteamTransport.Send(to, hello, hello.Length, reliable: true);
        }

        private void RefreshMembers()
        {
            Members.Clear();
            int count = SteamMatchmaking.GetNumLobbyMembers(Lobby);
            for (int i = 0; i < count; i++)
            {
                var m = SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i);
                if (m != Me) Members.Add(m);
            }

            HostId = SteamMatchmaking.GetLobbyOwner(Lobby);

            // Who we should be linked with.
            var wanted = new HashSet<ulong>();
            foreach (var m in Members)
                if (IsHost || m == HostId) wanted.Add(m.m_SteamID);

            var gone = new List<ulong>();
            foreach (var id in Peers.Keys) if (!wanted.Contains(id)) gone.Add(id);
            foreach (var id in gone)
            {
                SteamTransport.Close(Peers[id].Id);
                Peers.Remove(id);
            }

            foreach (var id in wanted)
            {
                if (Peers.ContainsKey(id)) continue;
                var steamId = new CSteamID(id);
                Peers[id] = new Peer { Id = steamId, Name = SteamFriends.GetFriendPersonaName(steamId), LastHeard = Time.unscaledTime };
                SendHello(steamId);
            }
        }

        private bool IsLobbyMember(CSteamID who)
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(Lobby);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i) == who) return true;
            return false;
        }

        public bool IsStale(Peer peer) => Time.unscaledTime - peer.LastHeard > PeerTimeout;

        public string NameOf(CSteamID id) => SteamFriends.GetFriendPersonaName(id);

        private void AddEvent(string text)
        {
            Plugin.Log.LogInfo(text);
            Events.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
            if (Events.Count > 8) Events.RemoveAt(0);
        }

        private void OnApplicationQuit()
        {
            _quitting = true;
            Leave("game closed");
        }

        private void OnDestroy()
        {
            if (!_quitting) Leave("mod unloaded");
            if (Instance == this) Instance = null;
        }
    }
}
