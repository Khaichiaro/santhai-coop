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
        public int Received;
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
        private Callback<GameRichPresenceJoinRequested_t> _richPresenceJoin;

        private const float AutoHostRetry = 30f;
        private float _nextAutoHost;
        /// <summary>Set when the player pressed Leave themselves; auto-host waits until they press Host again.</summary>
        private bool _autoHostPaused;

        private float _nextSteamCheck;
        private float _nextPing;
        private bool _quitting;

        private void Awake() => Instance = this;

        private void Update()
        {
            long t0 = Perf.T();
            try { UpdateTimed(); } finally { Perf.Add("CoopSession", t0); }
        }

        private void UpdateTimed()
        {
            Watchdog.Step = "CoopSession";
            if (!SteamReady)
            {
                if (Time.unscaledTime >= _nextSteamCheck)
                {
                    _nextSteamCheck = Time.unscaledTime + 1f;
                    TryInitSteam();
                }
                return;
            }

            // Always sit in our own friends-only lobby, so Shift+Tab -> friend -> "Invite to Game" just works.
            if (!InLobby && !Busy && Plugin.AutoHost.Value && !_autoHostPaused && Time.unscaledTime >= _nextAutoHost)
            {
                _nextAutoHost = Time.unscaledTime + AutoHostRetry;
                Host();
            }

            if (!InLobby) return;

            SteamTransport.Poll(OnMessageTimed);
            CheckHostGone(); // after reading this frame's messages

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
            _richPresenceJoin = Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoinRequested);

            SteamReady = true;
            AddEvent($"Steam ready: {SteamFriends.GetPersonaName()}");

            // Launched by Steam from an invite while the game was closed: "+connect_lobby <id>".
            if (TryParseConnect(string.Join(" ", Environment.GetCommandLineArgs()), out var launchLobby))
            {
                AddEvent("Joining lobby from launch invite...");
                Join(launchLobby);
            }
        }

        private static bool TryParseConnect(string text, out CSteamID lobby)
        {
            lobby = CSteamID.Nil;
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (parts[i] == "+connect_lobby" && ulong.TryParse(parts[i + 1], out ulong id))
                {
                    lobby = new CSteamID(id);
                    return lobby.IsValid();
                }
            }
            return false;
        }

        /// <summary>false while the host's world is closed to new players (Invite / Join Game disappear).</summary>
        private bool _richPresenceJoinable = true;

        public void UpdateRichPresence(bool joinable)
        {
            _richPresenceJoinable = joinable;
            if (InLobby) SetRichPresence();
        }

        private void SetRichPresence()
        {
            // "connect" makes Steam show "Invite to Game" / "Join Game" in the friends list and overlay.
            SteamFriends.SetRichPresence("connect", _richPresenceJoinable ? "+connect_lobby " + Lobby.m_SteamID : null);
            SteamFriends.SetRichPresence("steam_player_group", Lobby.m_SteamID.ToString());
            SteamFriends.SetRichPresence("steam_player_group_size", (Members.Count + 1).ToString());
        }

        private static void ClearRichPresence()
        {
            SteamFriends.SetRichPresence("connect", null);
            SteamFriends.SetRichPresence("steam_player_group", null);
            SteamFriends.SetRichPresence("steam_player_group_size", null);
        }

        // ---------------------------------------------------------------- public actions

        public void Host()
        {
            if (!SteamReady || InLobby || Busy) return;
            _autoHostPaused = false;
            Busy = true;
            AddEvent("Creating lobby...");
            SteamAPICall_t call = SteamMatchmaking.CreateLobby(CurrentLobbyType, MaxPlayers);
            _lobbyCreated.Set(call);
        }

        // ---------------------------------------------------------------- host settings (saved in the config file)

        public int MaxPlayers => Mathf.Clamp(Plugin.MaxPlayersSetting.Value, Plugin.MinPlayers, Plugin.MaxPlayersCap);
        public bool FriendsCanJoin => Plugin.FriendsCanJoin.Value;

        /// <summary>Player limit of the lobby we are in (the host's setting), or our own setting when not in one.</summary>
        public int LobbyLimit
        {
            get
            {
                if (!InLobby) return MaxPlayers;
                int limit = SteamMatchmaking.GetLobbyMemberLimit(Lobby);
                return limit > 0 ? limit : MaxPlayers;
            }
        }

        public int PlayerCount => InLobby ? Members.Count + 1 : 0;

        // "Invited only" is an invisible lobby (not a private one): nobody sees it, but the join code still works.
        private ELobbyType CurrentLobbyType =>
            FriendsCanJoin ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypeInvisible;

        // ---------------------------------------------------------------- join code

        private const string LobbyKeySecret = "join_secret";
        private const string CodeChars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I
        private string _codeSecret;

        private static string NewSecret()
        {
            var rnd = new System.Random();
            return new string(new[] { CodeChars[rnd.Next(32)], CodeChars[rnd.Next(32)] });
        }

        private static string Base32(ulong v, int digits)
        {
            var c = new char[digits];
            for (int i = digits - 1; i >= 0; i--) { c[i] = CodeChars[(int)(v & 31)]; v >>= 5; }
            return new string(c);
        }

        private static bool FromBase32(string s, out ulong v)
        {
            v = 0;
            foreach (char ch in s)
            {
                int d = CodeChars.IndexOf(ch);
                if (d < 0) return false;
                v = (v << 5) | (uint)d;
            }
            return true;
        }

        /// <summary>A normal Steam lobby id: public universe, chat account, lobby + matchmaking-lobby instance flags, 32-bit account.</summary>
        private static ulong LobbyIdOf(uint account) => (1UL << 56) | (8UL << 52) | (0x60000UL << 32) | account;

        /// <summary>Host: the code friends type to join this world (shown in the Multiplayer panel), e.g. ABC-DEF-GHJ.</summary>
        public string JoinCode
        {
            get
            {
                if (!IsHost) return "";
                string secret = SteamMatchmaking.GetLobbyData(Lobby, LobbyKeySecret);
                if (string.IsNullOrEmpty(secret)) return "";
                ulong id = Lobby.m_SteamID;
                string raw = LobbyIdOf((uint)(id & 0xFFFFFFFF)) == id ? Base32(id & 0xFFFFFFFF, 7) : Base32(id, 13);
                raw += secret;
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < raw.Length; i++) { if (i > 0 && i % 3 == 0) sb.Append('-'); sb.Append(raw[i]); }
                return sb.ToString();
            }
        }

        /// <summary>Friend: join the world whose code the host gave us. False when the code can't be right.</summary>
        public bool JoinByCode(string code)
        {
            if (!SteamReady || Busy || string.IsNullOrEmpty(code)) return false;
            var clean = new System.Text.StringBuilder();
            foreach (char ch in code.ToUpperInvariant())
                if (char.IsLetterOrDigit(ch)) clean.Append(ch);
            string s = clean.ToString();
            if (s.Length != 9 && s.Length != 15) return false;
            if (!FromBase32(s.Substring(0, s.Length - 2), out ulong v)) return false;
            ulong lobby = s.Length == 9 ? LobbyIdOf((uint)v) : v;
            AddEvent(Lang.T("กำลังเข้าโลกด้วยโค้ด...", "Joining with the code..."));
            _codeSecret = s.Substring(s.Length - 2);
            Join(new CSteamID(lobby));
            return true;
        }

        public void SetMaxPlayers(int value)
        {
            value = Mathf.Clamp(value, Plugin.MinPlayers, Plugin.MaxPlayersCap);
            if (IsHost) value = Mathf.Max(value, Members.Count + 1); // never below who is already here
            Plugin.MaxPlayersSetting.Value = value;
            if (IsHost) SteamMatchmaking.SetLobbyMemberLimit(Lobby, value);
        }

        /// <summary>true = any friend can "Join Game"; false = only people you invite.</summary>
        public void SetFriendsCanJoin(bool value)
        {
            Plugin.FriendsCanJoin.Value = value;
            if (IsHost) SteamMatchmaking.SetLobbyType(Lobby, CurrentLobbyType);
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

        /// <summary>Set once we are a guest in someone else's lobby (cleared on leave).</summary>
        private bool _joinedAsGuest;
        private float _hostCheckAfter;

        /// <summary>
        /// Guest: the host's game can close without Steam telling us for a while (and Steam may even hand us the lobby).
        /// If the host stops answering for 10 s, treat it as gone.
        /// </summary>
        private void CheckHostGone()
        {
            if (!InLobby || IsHost || HostId == CSteamID.Nil) return;
            // A long freeze (our own loading screen) is not the host's fault: give messages a frame to arrive.
            if (Time.unscaledDeltaTime > 0.5f) { _hostCheckAfter = Time.unscaledTime + 2f; return; }
            if (Time.unscaledTime < _hostCheckAfter) return;
            if (!Peers.TryGetValue(HostId.m_SteamID, out var host) || !host.HelloReceived) return;
            // The host's game freezes while it loads a map (can be 10 s+), and so can ours: be patient then.
            bool loading = Santhai.IsLoadingScene || (CoopFlow.Instance != null && !CoopFlow.Instance.HostInWorld);
            float limit = loading ? 60f : 30f;
            float silent = Time.unscaledTime - host.LastHeard;
            if (silent > limit)
            {
                Log($"No message from the host for {silent:0} s (got {host.Received} in total).");
                Leave("host not responding");
            }
        }

        public void Leave(string reason = "left", bool byUser = false)
        {
            if (!InLobby) return;
            _joinedAsGuest = false;
            if (byUser) _autoHostPaused = true;
            else _nextAutoHost = Time.unscaledTime + 3f; // e.g. host quit: go back to our own lobby shortly
            foreach (var peer in Peers.Values) SteamTransport.Close(peer.Id);
            SteamMatchmaking.LeaveLobby(Lobby);
            ClearRichPresence();
            _richPresenceJoinable = true;
            Peers.Clear();
            Members.Clear();
            PlayerSync.Instance?.ClearAll();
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
            SteamMatchmaking.SetLobbyData(lobby, LobbyKeySecret, NewSecret());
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
            string codeSecret = _codeSecret;
            _codeSecret = null;
            if (response != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                AddEvent(codeSecret != null
                    ? Lang.T($"เข้าด้วยโค้ดไม่ได้ ({response}) - โค้ดผิด หรือ host ปิดโลกไปแล้ว", $"Couldn't join with the code ({response}): wrong code, or the host closed the world")
                    : Lang.T($"เข้าห้องไม่ได้: {response}", $"Could not join lobby: {response}"));
                return;
            }
            if (codeSecret != null && SteamMatchmaking.GetLobbyData(lobby, LobbyKeySecret) != codeSecret)
            {
                SteamMatchmaking.LeaveLobby(lobby);
                AddEvent(Lang.T("โค้ดไม่ถูกต้อง - ลองตรวจโค้ดกับ host อีกครั้ง", "Wrong code. Check it with the host again"));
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
                        ? Lang.T("ห้องนี้ไม่ใช่ห้องของ Santhai Co-op", "That lobby is not a Santhai Co-op lobby.")
                        : Lang.T($"เวอร์ชัน mod ไม่ตรงกัน: host ใช้ {ver} คุณใช้ {Plugin.Version} - ลงเวอร์ชันเดียวกันก่อน",
                                 $"Mod version mismatch: host has {ver}, you have {Plugin.Version}. Update so both match."));
                    return;
                }
            }

            Lobby = lobby;
            HostId = owner;
            AddEvent(IsHost ? "Hosting. Invite friends with Shift+Tab -> right-click friend -> Invite to Game."
                            : $"Joined {SteamFriends.GetFriendPersonaName(owner)}'s game.");
            RefreshMembers();
        }

        private void OnRichPresenceJoinRequested(GameRichPresenceJoinRequested_t data)
        {
            if (!TryParseConnect(data.m_rgchConnect, out var lobby))
            {
                AddEvent($"Ignored join request with unknown data: {data.m_rgchConnect}");
                return;
            }
            if (lobby == Lobby) return;
            AddEvent($"Joining {SteamFriends.GetFriendPersonaName(data.m_steamIDFriend)}'s game...");
            Join(lobby);
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t data)
        {
            if (!InLobby || data.m_ulSteamIDLobby != Lobby.m_SteamID) return;
            var who = new CSteamID(data.m_ulSteamIDUserChanged);
            var change = (EChatMemberStateChange)data.m_rgfChatMemberStateChange;
            string name = SteamFriends.GetFriendPersonaName(who);

            if ((change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                AddEvent($"{name} joined");
                CoopChat.Instance?.System(Lang.T($"{name} เข้าร่วม", $"{name} joined"));
            }
            else
            {
                AddEvent($"{name} left");
                CoopChat.Instance?.System(Lang.T($"{name} ออกไปแล้ว", $"{name} left"));
                PlayerSync.Instance?.OnPlayerLeft(who.m_SteamID);
            }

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

        /// <summary>Handles one message; one that takes long (the game freezes for that long) is written down.</summary>
        private void OnMessageTimed(CSteamID from, byte[] data)
        {
            long t0 = Stopwatch.GetTimestamp();
            OnMessage(from, data);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (ms > 40.0) Plugin.Log.LogInfo($"Slow message: {(data.Length > 0 ? ((MsgType)data[0]).ToString() : "?")} from {NameOf(from)} took {ms:0} ms ({data.Length} bytes).");
        }

        /// <summary>One of the things done for a player who just connected; a slow one is written down.</summary>
        private static void Timed(string what, System.Action a)
        {
            long t0 = Stopwatch.GetTimestamp();
            try { a(); } catch (System.Exception e) { Plugin.Log.LogWarning($"New player, {what}: {e.Message}"); }
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (ms > 20.0) Plugin.Log.LogInfo($"New player: {what} took {ms:0} ms.");
        }

        private void OnMessage(CSteamID from, byte[] data)
        {
            if (data.Length == 0 || !Peers.TryGetValue(from.m_SteamID, out var peer)) return;
            peer.LastHeard = Time.unscaledTime;
            peer.Received++;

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
                        if (proto == Plugin.ProtocolVersion)
                        {
                            Timed("looks", () => PlayerSync.Instance?.OnPeerReady(from));
                            Timed("their character", () => MpWorlds.OnPeerReady(from));
                            if (IsHost) Timed("object records", () => WorldObjectSync.SendRecords(from));
                            if (IsHost) Timed("placed things", () => PlacedSync.SendFull(from));
                            if (IsHost) Timed("picked things", () => PickSync.SendFull(from));
                            if (IsHost) Timed("mod list", () => ModSync.SendList(from));
                        }
                    }
                    break;

                case MsgType.Ping:
                    SteamTransport.Send(from, Protocol.Pong(Protocol.ReadLong(data)), 9, reliable: false);
                    break;

                case MsgType.Pong:
                    long sent = Protocol.ReadLong(data);
                    peer.RttMs = (Stopwatch.GetTimestamp() - sent) * 1000.0 / Stopwatch.Frequency;
                    break;

                case MsgType.WorldState:
                    if (!IsHost && from == HostId && IsReady(peer)) WorldSync.Instance?.OnWorldState(data);
                    break;

                case MsgType.CharOffer:
                    if (!IsHost && from == HostId && IsReady(peer)) MpWorlds.OnCharOffer(from.m_SteamID, data);
                    break;

                case MsgType.PlacedFull:
                    if (!IsHost && from == HostId && IsReady(peer)) PlacedSync.OnFull(data);
                    break;

                case MsgType.MoneyDelta:
                    if (IsHost && IsReady(peer)) MoneySync.OnDelta(from.m_SteamID, data);
                    break;

                case MsgType.MoneyTotal:
                    if (!IsHost && from == HostId && IsReady(peer)) MoneySync.OnTotal(data);
                    break;

                case MsgType.WorldClosed:
                    if (!IsHost && from == HostId && IsReady(peer)) CoopFlow.Instance?.OnWorldClosed();
                    break;

                case MsgType.ObjRecords:
                    if (!IsHost && from == HostId && IsReady(peer)) WorldObjectSync.ReceiveRecords(data);
                    break;

                case MsgType.SaveNow:
                    if (!IsHost && from == HostId && IsReady(peer)) MpWorlds.OnHostSaved();
                    break;

                case MsgType.CharUpload:
                    if (IsHost && IsReady(peer)) MpWorlds.OnCharUpload(from.m_SteamID, data);
                    break;

                case MsgType.ChestAsk:
                    if (IsHost && IsReady(peer)) ChestSync.OnAsk(from, data);
                    break;

                case MsgType.ItemAsk:
                    if (IsHost && IsReady(peer)) GroundItemSync.OnAsk(from, data);
                    break;

                case MsgType.CorpseAsk:
                    if (IsHost && IsReady(peer)) CorpseSync.OnAsk(from, data);
                    break;

                case MsgType.ModList:
                    if (!IsHost && from == HostId && IsReady(peer)) ModSync.OnList(data);
                    break;

                case MsgType.ModAsk:
                    if (IsHost && IsReady(peer)) ModSync.OnAsk(from, data);
                    break;

                case MsgType.ModFile:
                    if (!IsHost && from == HostId && IsReady(peer)) ModSync.OnFile(data);
                    break;


                default:
                    if (Protocol.IsPlayerOwned((MsgType)data[0]) && data.Length >= 9 && IsReady(peer))
                        OnPlayerOwned(from, data);
                    break;
            }
        }

        private static bool IsReady(Peer p) => p.HelloReceived && p.Protocol == Plugin.ProtocolVersion;

        private void OnPlayerOwned(CSteamID from, byte[] data)
        {
            bool reliable = Protocol.IsReliable((MsgType)data[0]);
            ulong owner;
            if (IsHost)
            {
                // A client may only speak for itself; then pass it on to everyone else.
                owner = from.m_SteamID;
                Protocol.SetOwner(data, owner);
                foreach (var p in Peers.Values)
                    if (p.Id != from && IsReady(p)) SteamTransport.Send(p.Id, data, data.Length, reliable);
            }
            else
            {
                if (from != HostId) return;
                owner = Protocol.ReadOwner(data);
            }
            switch ((MsgType)data[0])
            {
                case MsgType.Chat: CoopChat.Instance?.Receive(owner, data); break;
                case MsgType.ItemSpawn:
                case MsgType.ItemMove:
                case MsgType.ItemRest:
                case MsgType.ItemTaken:
                case MsgType.ItemList: GroundItemSync.Receive(owner, data); break;
                case MsgType.ObjDestroyed:
                case MsgType.ObjHit: WorldObjectSync.Receive(owner, data); break;
                case MsgType.MonsterState:
                case MsgType.MonsterDeath:
                case MsgType.MonsterFx: MonsterSync.Instance?.OnAuthorityMessage(owner, data); break;
                case MsgType.PlayerFx: FxSync.ReceivePlayerFx(owner, data); break;
                case MsgType.SleepState:
                case MsgType.SleepNow: SleepSync.Receive(owner, data); break;
                case MsgType.HouseState: HouseLevels.Receive(owner, data); break;
                case MsgType.EffectSpawn:
                case MsgType.EffectGone:
                case MsgType.EffectMove:
                case MsgType.EffectSound:
                case MsgType.EffectText:
                case MsgType.EffectSpeech: EffectSync.Receive(owner, data); break;
                case MsgType.PickState:
                case MsgType.PickFull: PickSync.Receive(owner, data); break;
                case MsgType.MonsterAct: MonsterSync.Instance?.OnMonsterAct(owner, data); break;
                case MsgType.ObjFall: WorldObjectSync.ReceiveFall(owner, data); break;
                case MsgType.RainCall:
                case MsgType.FertGive: FarmSkills.Receive(owner, data); break;
                case MsgType.SummonState: LiveSync.ReceiveState(owner, data); break;
                case MsgType.SummonLook: LiveSync.ReceiveFull(owner, data); break;
                case MsgType.LivePush: LiveSync.ReceivePush(owner, data); break;
                case MsgType.LiveGone: LiveSync.ReceiveGone(owner, data); break;
                case MsgType.LiveHit: LiveSync.ReceiveHit(owner, data); break;
                case MsgType.MonsterWarp: MonsterSync.Instance?.OnWarpRequest(owner, data); break;
                case MsgType.PlayerHide: CombatSync.ReceiveHide(owner, data); break;
                case MsgType.MonsterStun: CombatSync.ReceiveStun(owner, data); break;
                case MsgType.BalloonHere: CombatSync.ReceiveBalloon(owner, data); break;
                case MsgType.StayList: StaySync.Receive(owner, data); break;
                case MsgType.HostEvents: WorldEvents.Receive(owner, data); break;
                case MsgType.DockSkills: DockBoats.Receive(owner, data); break;
                case MsgType.BossProgress:
                case MsgType.BossWarp:
                case MsgType.BossDown:
                case MsgType.BossHit: BossGate.Receive(owner, data); break;
                case MsgType.Wedding: Marriage.Receive(owner, data); break;
                case MsgType.SpouseState: SpouseShare.Receive(owner, data); break;
                case MsgType.AnimalAct: AnimalSync.ReceiveAct(owner, data); break;
                case MsgType.TroughDelta: AnimalSync.ReceiveTrough(owner, data, seed: false); break;
                case MsgType.TroughSeed: AnimalSync.ReceiveTrough(owner, data, seed: true); break;
                case MsgType.TroughLevel: AnimalSync.ReceiveLevels(owner, data); break;
                case MsgType.AnimalHand: AnimalSync.ReceiveHand(owner, data); break;
                case MsgType.FarmUpgrades: FarmBuildings.Receive(owner, data); break;
                case MsgType.PenHere: FarmBuildings.ReceivePen(owner, data); break;
                case MsgType.MonsterHit: MonsterSync.Instance?.OnRemoteHit(owner, data); break;
                case MsgType.MonsterAttack: PlayerProxies.Receive(owner, data); break;
                case MsgType.PlacedAdd:
                case MsgType.PlacedRemove:
                case MsgType.PlacedData: PlacedSync.Receive(owner, data); break;
                case MsgType.VillagerState: VillagerSync.Instance?.Receive(owner, data); break;
                case MsgType.VillagerHold: VillagerSync.Instance?.ReceiveHold(owner, data); break;
                case MsgType.ChestData: ChestSync.Receive(owner, data); break;
                case MsgType.BuffBoxes:
                case MsgType.BuffBoxTaken: BuffBoxSync.Receive(owner, data); break;
                case MsgType.Looks: LookSync.Receive(owner, data); break;
                case MsgType.CorpseNew:
                case MsgType.CorpseTake:
                case MsgType.CorpseGone: CorpseSync.Receive(owner, data); break;
                default: PlayerSync.Instance?.Receive(owner, data); break;
            }
        }

        /// <summary>Host -> every ready client (client -> host). Same routing as <see cref="SendOwned"/>.</summary>
        public void Broadcast(byte[] data, bool reliable) => SendOwned(data, reliable);

        /// <summary>Sends one of our player-owned messages: host -> every client, client -> host.</summary>
        public void SendOwned(byte[] data, bool reliable)
        {
            foreach (var p in Peers.Values)
                if (IsReady(p)) SteamTransport.Send(p.Id, data, data.Length, reliable);
        }

        /// <summary>Client -> host only.</summary>
        public void SendToHost(byte[] data, bool reliable)
        {
            if (!IsHost && Peers.TryGetValue(HostId.m_SteamID, out var p) && IsReady(p))
                SteamTransport.Send(p.Id, data, data.Length, reliable);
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

            var owner = SteamMatchmaking.GetLobbyOwner(Lobby);
            // We joined someone else's lobby and Steam made US the owner: the host is gone (game closed / crashed).
            if (_joinedAsGuest && owner == Me && HostId != CSteamID.Nil && HostId != Me)
            {
                Leave("host closed the game");
                return;
            }
            HostId = owner;
            if (HostId != Me && HostId != CSteamID.Nil) _joinedAsGuest = true;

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

            SetRichPresence();
        }

        private bool IsLobbyMember(CSteamID who)
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(Lobby);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(Lobby, i) == who) return true;
            return false;
        }

        public bool IsStale(Peer peer) => Time.unscaledTime - peer.LastHeard > PeerTimeout;

        /// <summary>Character names other players are using in the world (from their PlayerState).</summary>
        public readonly Dictionary<ulong, string> CharNames = new Dictionary<ulong, string>();

        /// <summary>Steam name: used on lobby screens (Multiplayer panel, F8, banners, join/leave messages).</summary>
        public string NameOf(CSteamID id) => SteamFriends.GetFriendPersonaName(id);

        /// <summary>Name inside the game (name tags, chat, warps): the character's name once known, else the Steam name.</summary>
        public string InGameName(ulong id)
        {
            if (id == Me.m_SteamID)
            {
                string mine = LocalCharacterName();
                if (!string.IsNullOrEmpty(mine)) return mine;
            }
            else if (CharNames.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n)) return n;
            return SteamFriends.GetFriendPersonaName(new CSteamID(id));
        }

        /// <summary>Our character's name while we are in a world ("" in the menu).</summary>
        public static string LocalCharacterName()
        {
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null || string.IsNullOrEmpty(pm.PlayerUID) || !CoopFlow.LocalInWorld) return "";
            if (_nameUid != pm.PlayerUID) { _nameUid = pm.PlayerUID; _name = SaveTool.GetString(pm.PlayerUID + "_NAME", ""); }
            return _name;
        }
        private static string _nameUid, _name;

        public void Log(string text) => AddEvent(text);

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
