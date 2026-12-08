using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LiteNetLib;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Core.Relay;
using OutlandersMultiplayer.Core.Session;
using OutlandersMultiplayer.Core.Snapshots;
using OutlandersMultiplayer.Core.State;
using OutlandersMultiplayer.Mod.Game;
using OutlandersMultiplayer.Mod.Networking;

namespace OutlandersMultiplayer.Mod;

public sealed partial class MultiplayerController : IDisposable
{
    public const string InsecureLocalRelayEnvironmentVariable = "OUTLANDERS_RELAY_ALLOW_INSECURE_LOCALHOST";

    private readonly SessionState _state;
    private readonly Action<string> _log;
    private readonly bool _captureNativeCompatibility;
    private RuntimeCompatibility _compatibility;
    private readonly SandboxWorldBridge? _world;
    private readonly SnapshotReceiver _snapshotReceiver = new();
    private readonly Dictionary<string, string> _relayPlayerNames = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _worldPlayerNames = new();
    private readonly LiveSyncHost _liveSyncHost = new();
    private readonly LiveSyncClient _liveSyncClient = new();
    private readonly SnapshotHashTracker _snapshotHashes = new();
    private LiteNetLibDirectTransport? _transport;
    private IRelayTransport? _relayTransport;
    private SnapshotPackage? _hostSnapshot;
    private uint _nextSequence = 1;
    private uint _nextPlayerId = 2;
    private string _sessionKey = string.Empty;
    private string _expectedHostSaveHash = string.Empty;
    private uint _localPlayerId;
    private bool _isHost;
    private bool _worldSession;
    private int? _sharedWorldIdentity;
    private bool _guestReady;
    private bool _retryConstructionRefresh;
    private readonly HashSet<BuildingAddress> _pendingConstructionRepairs = new();
    private bool _initialLoadScheduled;
    private long _lastRefreshRequest;
    private long _progressDeadline;
    private string? _worldFailure;
    private string? _joiningPeer;
    private readonly Queue<ProtocolEnvelope> _deferredWorldMessages = new();
    private int _deferredWorldBytes;
    private readonly HashSet<string> _readyPeers = new(StringComparer.Ordinal);
    private string _hostName = "Host";

    private static readonly TimeSpan WorldProgressTimeout = TimeSpan.FromSeconds(75);
    private const string ConstructionCatchUpNotice = "A building update is catching up from the host.";

    private const string HostSenderId = "host";
    private IReadOnlyList<string> _hostingSaveCandidates = Array.Empty<string>();
    private string? _selectedHostingSavePath;

    public MultiplayerController(SessionState state, Action<string> log, RuntimeCompatibility? compatibility = null, SandboxWorldBridge? world = null)
    {
        _state = state;
        _log = log;
        _world = world;
        _captureNativeCompatibility = compatibility == null;
        _compatibility = compatibility ?? new RuntimeCompatibility();
        RefreshHostingSaveSelection();
    }

    public SessionState State => _state;
    public uint LocalPlayerId => !_worldSession || _isHost || CanSyncWorld ? _localPlayerId : 0;
    public bool IsHost => _isHost;
    public bool HasSession => _worldSession || _transport != null || _relayTransport != null;
    public bool CanHostWorld => _world?.IsSandboxReady == true;
    public string WorldCode { get; private set; } = string.Empty;
    public bool CanSyncWorld => IsWorldGuest && !_initialLoadScheduled;
    public bool IsWorldGuest => _worldSession && !_isHost && _guestReady;
    internal bool UsesHostConstruction => _worldSession && !_isHost && (_guestReady || _initialLoadScheduled);
    internal bool IsSharedWorld => _worldSession;
    internal int? ActiveWorldIdentity => _sharedWorldIdentity;
    internal int WorldSessionGeneration { get; private set; }
    public bool AllowsInsecureLocalRelay =>
        string.Equals(
            Environment.GetEnvironmentVariable(InsecureLocalRelayEnvironmentVariable),
            "1",
            StringComparison.Ordinal);

    public event Action<CommandEnvelope>? AcceptedCommandReceived;
    public event Func<CommandEnvelope, string?>? ApplyingAcceptedCommand;
    public event Action<long, string, string>? StateDivergenceDetected;
    public event Func<CommandEnvelope, string?>? PlayerIntentValidating;
    public IReadOnlyList<string> HostingSaveCandidates => _hostingSaveCandidates;
    public string? SelectedHostingSavePath => _selectedHostingSavePath;
    public string HostingSaveDisplayPath => _selectedHostingSavePath == null
        ? (_hostingSaveCandidates.Count > 1 ? $"Select one of {_hostingSaveCandidates.Count} saves" : "No eligible save")
        : OutlandersSaveLocator.GetHostingSaveDisplayPath(_selectedHostingSavePath);

    public void RefreshHostingSaveSelection()
    {
        var previousSelection = _selectedHostingSavePath;
        var discovery = OutlandersSaveLocator.DiscoverHostingSaves();
        _hostingSaveCandidates = discovery.Candidates;
        _selectedHostingSavePath = FindCandidate(previousSelection) ?? discovery.SelectedPath;
    }

    public void SelectNextHostingSave()
    {
        SelectHostingSave(1);
    }

    public void SelectPreviousHostingSave()
    {
        SelectHostingSave(-1);
    }

    public bool SelectActiveHostingSave(string activeSavePath)
    {
        var discovery = OutlandersSaveLocator.DiscoverHostingSaves(activeSavePath);
        _hostingSaveCandidates = discovery.Candidates;
        _selectedHostingSavePath = discovery.SelectedPath;
        if (_selectedHostingSavePath == null)
        {
            _state.SetError(discovery.Error);
            return false;
        }

        _log($"Selected active Outlanders save {_selectedHostingSavePath}");
        ClearSaveSelectionError();
        return true;
    }

    public void HostWorld()
    {
        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        if (_world?.WorldIdentity is not int identity)
        {
            _state.SetError("Open a sandbox before hosting.");
            return;
        }

        var steam = new SteamRelayTransport();
        _relayTransport = steam;
        _worldSession = true;
        _isHost = true;
        _sharedWorldIdentity = identity;
        _sessionKey = JoinCode.CreateSessionKey();
        _state.SetStatus(SessionStatus.Joining, "Starting world share…");
        steam.Connected += () =>
        {
            WorldCode = SteamInviteCode.Encode(steam.LocalSteamId, _sessionKey);
            _hostName = steam.PlayerName;
            InitializeHostLiveSync();
            UpdateHostPlayers();
        };
        steam.ClientDisconnected += WorldPeerDisconnected;
        steam.MessageReceived += HandleHostRelayMessage;
        steam.StatusReceived += _log;
        steam.ConnectionFailed += FailWorld;
        steam.Rejected += FailWorld;
        steam.Disconnected += FailWorld;
        try
        {
            steam.Host();
        }
        catch (Exception ex)
        {
            FailWorld(ex.Message);
        }
    }

    public void JoinWorld(string code)
    {
        if (!SteamInviteCode.TryDecode(code, out var invite))
        {
            _state.SetError("Enter the world code your friend shared.");
            return;
        }

        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        if (_world == null)
        {
            _state.SetError("The sandbox loader is unavailable.");
            return;
        }

        var steam = new SteamRelayTransport();
        _relayTransport = steam;
        _worldSession = true;
        _sessionKey = invite.SessionKey;
        _state.SetStatus(SessionStatus.Joining, "Connecting to your friend…");
        ExtendProgressDeadline();
        steam.Connected += () =>
        {
            _state.SetStatus(SessionStatus.Joining, "Requesting the current sandbox…");
            SendHandshake(steam.PlayerName);
        };
        steam.MessageReceived += (_, envelope) => HandleClientEnvelope(envelope);
        steam.StatusReceived += _log;
        steam.ConnectionFailed += FailWorld;
        steam.Rejected += FailWorld;
        steam.Disconnected += FailWorld;
        try
        {
            steam.Join(invite.SteamId);
        }
        catch (Exception ex)
        {
            FailWorld(ex.Message);
        }
    }

    private void ExtendProgressDeadline(TimeSpan? allowed = null) =>
        _progressDeadline = Environment.TickCount64 + (long)(allowed ?? WorldProgressTimeout).TotalMilliseconds;

    private void FailWorld(string reason)
    {
        _worldFailure ??= string.IsNullOrWhiteSpace(reason) ? "The world connection ended." : reason;
    }

    private void WorldPeerDisconnected(string connectionId)
    {
        if (_joiningPeer != connectionId && !_readyPeers.Contains(connectionId)) return;
        if (_joiningPeer == connectionId) _joiningPeer = null;
        _hostJoinDeadline = 0;
        _readyPeers.Remove(connectionId);
        ResetCursorPresence();
        _relayPlayerNames.Remove(connectionId);
        _worldPlayerNames.Clear();
        _liveSyncHost.UnregisterPlayer(connectionId);
        _snapshotHashes.UnregisterPeer(connectionId);
        _hostSnapshot = null;
        if (_pendingHostSnapshot?.ConnectionId == connectionId) CancelPendingHostSnapshot();
        if (_steamSnapshotSend?.ConnectionId == connectionId) _steamSnapshotSend = null;
        UpdateHostPlayers();
    }

    private void UpdateHostPlayers()
    {
        _state.SetPlayers(new[] { _hostName }.Concat(_readyPeers.Select(id => _relayPlayerNames[id])));
        var status = _readyPeers.Count > 0
            ? $"Playing with {_relayPlayerNames[_readyPeers.First()]}"
            : _joiningPeer != null ? "Your friend is loading the sandbox…" : "Waiting for your friend to join";
        _state.SetStatus(SessionStatus.Hosting, status);
    }

    private void HandleWorldHandshake(string connectionId, HandshakeRequest request)
    {
        void Reject(string reason)
        {
            var payload = new HandshakeResponse { Accepted = false, Reason = reason }.ToPayload();
            _relayTransport?.SendToClient(connectionId,
                new ProtocolEnvelope(ProtocolMessageType.HandshakeRejected, NextSequence(), payload));
        }

        if (_joiningPeer == connectionId || _readyPeers.Contains(connectionId)) return;
        var rejection = HandshakeValidator.ValidateClient(request, _sessionKey, _compatibility);
        if (rejection != null)
        {
            Reject(rejection);
            return;
        }

        if (_joiningPeer != null || _readyPeers.Count > 0)
        {
            Reject("This world already has a guest.");
            return;
        }

        _joiningPeer = connectionId;
        _relayPlayerNames[connectionId] = request.PlayerName;
        UpdateHostPlayers();

        void CaptureFailed(string reason)
        {
            if (_joiningPeer != connectionId) return;
            Reject("The host couldn’t share the sandbox. Ask them to check Outlanders and try again.");
            _log($"Could not share the sandbox: {reason}");
            WorldPeerDisconnected(connectionId);
            _state.SetNotice("Your sandbox could not be shared. Check that it is open and try again.");
        }

        _world!.Capture(bytes =>
        {
            if (_joiningPeer != connectionId) return;
            StartSnapshotPackaging(connectionId, bytes, package =>
            {
                _hostSnapshot = package;
                var response = ValidateHandshake(request);
                response.SnapshotRequired = true;
                response.HostName = _hostName;
                response.AssignedPlayerId = _nextPlayerId++;
                _worldPlayerNames[response.AssignedPlayerId] = request.PlayerName;
                _liveSyncHost.RegisterPlayer(connectionId, response.AssignedPlayerId);
                _snapshotHashes.RegisterPeer(connectionId);
                _snapshotHashes.ExpectSnapshot(connectionId, _hostSnapshot.Manifest.SnapshotId);
                _relayTransport!.SendToClient(connectionId,
                    new ProtocolEnvelope(ProtocolMessageType.HandshakeAccepted, NextSequence(), response.ToPayload()));
                SendRelaySnapshot(connectionId);
            }, CaptureFailed);
        }, CaptureFailed);
    }

    public void LeaveWorld()
    {
        var leavingGuestWorld = _worldSession && !_isHost;
        Disconnect();
        if (leavingGuestWorld) _world?.Leave();
    }

    public void SyncWorld()
    {
        if (RequestWorldUpdates() && _pendingConstructionRepairs.Count == 0)
            _state.SetNotice("Requested the host’s latest construction and clock updates.");
    }

    private bool RequestWorldUpdates()
    {
        var now = Environment.TickCount64;
        if (!CanSyncWorld || (_lastRefreshRequest != 0 && now - _lastRefreshRequest < 1000)) return false;
        _lastRefreshRequest = now;
        _relayTransport?.Send(new ProtocolEnvelope(ProtocolMessageType.WorldRefreshRequest, NextSequence(), Array.Empty<byte>()));
        return true;
    }

    internal void ReportConstructionRepaired(BuildingAddress address)
    {
        if (!_pendingConstructionRepairs.Remove(address) || _pendingConstructionRepairs.Count != 0) return;
        _retryConstructionRefresh = false;
        if (_state.Notice == ConstructionCatchUpNotice) _state.SetNotice(string.Empty);
    }

    private void BroadcastToPeers(ProtocolEnvelope envelope)
    {
        _transport?.Broadcast(envelope);
        if (_worldSession)
        {
            if (envelope.Type == ProtocolMessageType.AcceptedCommand && _joiningPeer is { } joiningPeer &&
                !BufferSnapshotCommand(joiningPeer, envelope) && _hostSnapshot != null)
                _relayTransport?.SendToClient(joiningPeer, envelope);
            foreach (var peer in _readyPeers)
            {
                if (!BufferSnapshotCommand(peer, envelope)) _relayTransport?.SendToClient(peer, envelope);
            }
        }
        else
        {
            _relayTransport?.Send(envelope);
        }
    }

    public void Host(int port, string sessionKey)
    {
        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        if (!TrySetSessionKey(sessionKey, "Direct hosting")) return;

        if (!TryPrepareHostSnapshot(out var savePath))
        {
            return;
        }

        InitializeHostLiveSync();
        _transport = new LiteNetLibDirectTransport();
        _transport.ConnectionRequested += request => request.AcceptIfKey(_sessionKey);
        _transport.PeerConnected += peer =>
        {
            _state.SetPlayers(new[] { "Host", peer.ToString() });
            _log($"Client connected: {peer}");
        };
        _transport.PeerDisconnected += (peer, info) =>
        {
            var senderId = DirectSenderId(peer);
            _liveSyncHost.UnregisterPlayer(senderId);
            _snapshotHashes.UnregisterPeer(senderId);
            _state.SetPlayers(new[] { "Host" });
            _log($"Client disconnected: {peer} ({info.Reason})");
        };
        _transport.MessageReceived += HandleHostMessage;
        if (!TryStartDirectConnection(() => _transport.StartServer(port))) return;
        _state.SetPlayers(new[] { "Host" });
        _state.SetStatus(SessionStatus.Hosting, $"Hosting on UDP {port}");
        _log($"Hosting Outlanders multiplayer from {savePath}");
    }

    public void Join(string host, int port, string sessionKey, string playerName)
    {
        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        _isHost = false;
        if (!TrySetSessionKey(sessionKey, "Direct join")) return;
        _snapshotReceiver.Reset();

        _transport = new LiteNetLibDirectTransport();
        _transport.PeerConnected += peer =>
        {
            _state.SetStatus(SessionStatus.Connected, $"Connected to {host}:{port}");
            SendHandshake(playerName);
        };
        _transport.PeerDisconnected += (peer, info) =>
        {
            _state.SetStatus(SessionStatus.Offline, $"Disconnected: {info.Reason}");
        };
        _transport.MessageReceived += HandleClientMessage;
        if (!TryStartDirectConnection(() => _transport.StartClient(host, port, _sessionKey))) return;
        _state.SetStatus(SessionStatus.Joining, $"Joining {host}:{port}");
    }

    private bool TryStartDirectConnection(Action start)
    {
        try
        {
            start();
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ArgumentException)
        {
            Disconnect();
            _state.SetError(ex.Message);
            _log(ex.Message);
            return false;
        }
    }

    public void HostViaRelay(string relayHost, int relayPort, string roomCode, string sessionKey)
    {
        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        if (!TrySetSessionKey(sessionKey, "Relay hosting")) return;

        if (!TryPrepareHostSnapshot(out var savePath))
        {
            return;
        }

        InitializeHostLiveSync();
        var transport = CreateRelayTransport(relayHost);
        _relayTransport = transport;
        _relayTransport.Connected += () => _state.SetStatus(SessionStatus.Hosting, $"Relay host room {roomCode}");
        _relayTransport.ConnectionFailed += reason => _state.SetError(reason);
        _relayTransport.StatusReceived += status => _log($"Relay status: {status}");
        _relayTransport.Rejected += reason => _state.SetError(reason);
        _relayTransport.Disconnected += reason => _state.SetError($"Relay disconnected: {reason}");
        _relayTransport.MessageReceived += HandleHostRelayMessage;
        if (!TryStartRelayConnection(transport, relayHost, relayPort, new RelayJoinRequest
        {
            Role = RelayRole.Host,
            RoomCode = roomCode,
            SessionKey = _sessionKey,
            PlayerName = "Host"
        }))
        {
            return;
        }

        _state.SetPlayers(new[] { "Host" });
        _state.SetStatus(SessionStatus.Joining, $"Connecting to relay {relayHost}:{relayPort}...");
        _log($"Hosting Outlanders multiplayer via relay from {savePath}");
    }

    public void JoinViaRelay(string relayHost, int relayPort, string roomCode, string sessionKey, string playerName)
    {
        Disconnect();
        if (!EnsureRuntimeCompatibility()) return;
        _isHost = false;
        if (!TrySetSessionKey(sessionKey, "Relay join")) return;
        _snapshotReceiver.Reset();

        var transport = CreateRelayTransport(relayHost);
        _relayTransport = transport;
        _relayTransport.Connected += () =>
        {
            _state.SetStatus(SessionStatus.Connected, $"Connected to relay room {roomCode}");
            SendHandshake(playerName);
        };
        _relayTransport.ConnectionFailed += reason => _state.SetError(reason);
        _relayTransport.StatusReceived += status => _log($"Relay status: {status}");
        _relayTransport.Rejected += reason => _state.SetError(reason);
        _relayTransport.Disconnected += reason => _state.SetError($"Relay disconnected: {reason}");
        _relayTransport.MessageReceived += (_, envelope) => HandleClientRelayMessage(envelope);
        if (!TryStartRelayConnection(transport, relayHost, relayPort, new RelayJoinRequest
        {
            Role = RelayRole.Client,
            RoomCode = roomCode,
            SessionKey = _sessionKey,
            PlayerName = string.IsNullOrWhiteSpace(playerName) ? Environment.UserName : playerName
        }))
        {
            return;
        }

        _state.SetStatus(SessionStatus.Joining, $"Connecting to relay {relayHost}:{relayPort}...");
    }

    public void Poll()
    {
        try
        {
            // A scene can change between native updates. Retire the old session
            // before transport callbacks can apply an action to the next world.
            if (_worldSession && (_isHost || _guestReady) && _world?.WorldIdentity != _sharedWorldIdentity)
                FailWorld("The shared sandbox was closed.");
            if (_worldFailure == null)
            {
                _transport?.Poll();
                _relayTransport?.Poll();
                if (_worldSession && _worldFailure == null)
                {
                    PollSnapshotWork();
                    CompleteGuestJoin();
                    PumpSteamSnapshot();
                    CheckPendingWorldJoin();
                    if (_retryConstructionRefresh && RequestWorldUpdates()) _retryConstructionRefresh = false;
                    if (!_isHost && !CanSyncWorld && Environment.TickCount64 >= _progressDeadline)
                        FailWorld("The sandbox stopped loading. Check that your friend is still hosting.");
                }
            }
        }
        catch (Exception ex)
        {
            if (_worldSession) FailWorld(ex.Message);
            else _state.SetError(ex.Message);
            _log(ex.ToString());
        }

        if (_worldFailure is { } failure)
        {
            LeaveWorld();
            _state.SetError(failure);
        }
    }

    private TcpRelayTransport CreateRelayTransport(string relayHost)
    {
        if (AllowsInsecureLocalRelay && RelayTransportSecurity.IsLiteralLoopback(relayHost))
        {
            _log("WARNING: using plaintext relay transport for loopback development only.");
            return new TcpRelayTransport(security: RelayTransportSecurity.InsecureLocalhost);
        }

        return new TcpRelayTransport();
    }

    public void Disconnect()
    {
        WorldSessionGeneration++;
        CancelPendingHostSnapshot();
        _pendingGuestSnapshot?.Work.Cancel();
        _pendingGuestSnapshot = null;
        _loadedGuestSnapshot = null;
        _steamSnapshotSend = null;
        _world?.Reset();
        _transport?.Stop();
        _transport?.Dispose();
        _transport = null;
        _relayTransport?.Stop();
        _relayTransport?.Dispose();
        _relayTransport = null;
        _hostSnapshot = null;
        _hostJoinDeadline = 0;
        _progressDeadline = 0;
        _worldSession = false;
        _guestReady = false;
        _retryConstructionRefresh = false;
        _pendingConstructionRepairs.Clear();
        _initialLoadScheduled = false;
        _lastRefreshRequest = default;
        _sharedWorldIdentity = null;
        _worldFailure = null;
        _joiningPeer = null;
        _readyPeers.Clear();
        ResetCursorPresence();
        _deferredWorldMessages.Clear();
        _deferredWorldBytes = 0;
        _hostName = "Host";
        WorldCode = string.Empty;
        _sessionKey = string.Empty;
        _expectedHostSaveHash = string.Empty;
        _snapshotReceiver.Reset();
        _relayPlayerNames.Clear();
        _worldPlayerNames.Clear();
        _liveSyncHost.Reset();
        _liveSyncClient.Reset();
        _snapshotHashes.Reset();
        _localPlayerId = 0;
        _isHost = false;
        _nextPlayerId = 2;
        _nextSequence = 1;
        _state.ClearRequiredAction();
        _state.SetStatus(SessionStatus.Offline, "Offline");
        _state.SetPlayers(Array.Empty<string>());
    }

    public void Dispose()
    {
        Disconnect();
    }

    public bool SendPlayerIntent(CommandEnvelope intent)
    {
        if (intent == null) throw new ArgumentNullException(nameof(intent));
        if (LocalPlayerId == 0)
        {
            _state.SetError("Complete the multiplayer handshake before sending player intents.");
            return false;
        }

        var normalized = new CommandEnvelope
        {
            CommandId = 0,
            PlayerId = _localPlayerId,
            SimulationTick = intent.SimulationTick,
            CommandType = intent.CommandType,
            JsonPayload = intent.JsonPayload
        };
        ProtocolEnvelope envelope;
        try
        {
            envelope = new ProtocolEnvelope(ProtocolMessageType.PlayerIntent, NextSequence(), normalized.ToPayload());
        }
        catch (Exception ex)
        {
            _state.SetError($"Player intent is invalid: {ex.Message}");
            return false;
        }

        if (_isHost)
        {
            return AcceptAndBroadcastIntent(HostSenderId, envelope, reason => _state.SetNotice(reason));
        }

        _transport?.SendToServer(envelope);
        _relayTransport?.Send(envelope);
        return _transport != null || _relayTransport != null;
    }

    public bool PublishStateHash(long simulationTick, string hash)
    {
        if (LocalPlayerId == 0)
        {
            _state.SetError("Complete the multiplayer handshake before publishing state hashes.");
            return false;
        }

        var stateHash = new SimulationStateHash
        {
            PlayerId = _localPlayerId,
            SimulationTick = simulationTick,
            Hash = hash ?? string.Empty
        };
        try
        {
            _liveSyncClient.RecordLocalStateHash(stateHash);
            if (_isHost)
            {
                _liveSyncHost.SetAuthoritativeStateHash(stateHash);
            }
        }
        catch (Exception ex)
        {
            _state.SetError(ex.Message);
            return false;
        }

        if (_isHost)
        {
            var authoritative = new ProtocolEnvelope(ProtocolMessageType.StateHash, NextSequence(), stateHash.ToPayload());
            BroadcastToPeers(authoritative);
            return true;
        }

        var report = new ProtocolEnvelope(ProtocolMessageType.StateHash, NextSequence(), stateHash.ToPayload());
        _transport?.SendToServer(report);
        _relayTransport?.Send(report);
        return _transport != null || _relayTransport != null;
    }

    private void SelectHostingSave(int direction)
    {
        RefreshHostingSaveSelection();
        if (_hostingSaveCandidates.Count == 0)
        {
            _state.SetError("No eligible top-level Endless/Sandbox save was found.");
            return;
        }

        var currentIndex = -1;
        for (var index = 0; index < _hostingSaveCandidates.Count; index++)
        {
            if (string.Equals(_hostingSaveCandidates[index], _selectedHostingSavePath, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = index;
                break;
            }
        }

        var nextIndex = currentIndex < 0
            ? (direction > 0 ? 0 : _hostingSaveCandidates.Count - 1)
            : (currentIndex + direction + _hostingSaveCandidates.Count) % _hostingSaveCandidates.Count;
        _selectedHostingSavePath = _hostingSaveCandidates[nextIndex];
        _log($"Selected Outlanders save {_selectedHostingSavePath}");
        ClearSaveSelectionError();
    }

    private void ClearSaveSelectionError()
    {
        var error = _state.LastError;
        if (_state.Status == SessionStatus.Error
            && (error.StartsWith("Multiple eligible saves", StringComparison.Ordinal)
                || error.StartsWith("No eligible", StringComparison.Ordinal)
                || error.StartsWith("Active save", StringComparison.Ordinal)))
        {
            _state.SetStatus(SessionStatus.Offline, $"Selected save: {HostingSaveDisplayPath}");
        }
    }

    private string? FindCandidate(string? path)
    {
        if (path == null)
        {
            return null;
        }

        foreach (var candidate in _hostingSaveCandidates)
        {
            if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private bool TryPrepareHostSnapshot(out string savePath)
    {
        savePath = string.Empty;
        RefreshHostingSaveSelection();
        if (_selectedHostingSavePath == null)
        {
            var error = _hostingSaveCandidates.Count > 1
                ? "Multiple eligible saves were found. Select the exact save in the multiplayer overlay before hosting."
                : "No eligible top-level Endless/Sandbox save was found. Load or create a normal save, then refresh.";
            _state.SetError(error);
            return false;
        }

        var validation = OutlandersSaveLocator.DiscoverHostingSaves(_selectedHostingSavePath);
        if (validation.SelectedPath == null)
        {
            _selectedHostingSavePath = null;
            _state.SetError(validation.Error);
            return false;
        }

        savePath = validation.SelectedPath;
        try
        {
            _hostSnapshot = SnapshotService.Create(Path.GetFileName(savePath), File.ReadAllBytes(savePath));
            return true;
        }
        catch (Exception ex)
        {
            _hostSnapshot = null;
            _state.SetError($"Selected save could not be read: {ex.Message}");
            return false;
        }
    }

    private bool TryStartRelayConnection(
        TcpRelayTransport transport,
        string relayHost,
        int relayPort,
        RelayJoinRequest joinRequest)
    {
        try
        {
            transport.Connect(relayHost, relayPort, joinRequest);
            return true;
        }
        catch (Exception ex)
        {
            transport.Dispose();
            if (ReferenceEquals(_relayTransport, transport))
            {
                _relayTransport = null;
            }

            var message = $"Relay connection could not start: {ex.Message}";
            _state.SetError(message);
            _log(message);
            return false;
        }
    }

    private void SendHandshake(string playerName)
    {
        var localSaveHash = _worldSession ? string.Empty : GetLocalSaveHash();
        var request = new HandshakeRequest
        {
            PlayerName = string.IsNullOrWhiteSpace(playerName) ? Environment.UserName : playerName,
            SessionKey = _sessionKey,
            ProtocolVersion = _compatibility.ProtocolVersion,
            OutlandersBuildGuid = _compatibility.OutlandersBuildGuid,
            UnityVersion = _compatibility.UnityVersion,
            ModVersion = _compatibility.ModVersion,
            SpeedUpVersion = _compatibility.SpeedUpVersion,
            SaveHash = localSaveHash
        };

        _transport?.SendToServer(new ProtocolEnvelope(ProtocolMessageType.HandshakeRequest, NextSequence(), request.ToPayload()));
        _relayTransport?.Send(new ProtocolEnvelope(ProtocolMessageType.HandshakeRequest, NextSequence(), request.ToPayload()));
    }

    private void HandleHostMessage(NetPeer peer, ProtocolEnvelope envelope)
    {
        var senderId = DirectSenderId(peer);
        if (envelope.Type == ProtocolMessageType.PlayerIntent)
        {
            AcceptAndBroadcastIntent(senderId, envelope, reason => SendDirectRejection(peer, reason));
            return;
        }

        if (envelope.Type == ProtocolMessageType.StateHash)
        {
            CheckClientStateHash(senderId, envelope, authoritative => _transport?.Send(peer, authoritative));
            return;
        }

        if (envelope.Type == ProtocolMessageType.SnapshotStateHash)
        {
            CheckSnapshotStateHash(senderId, envelope, () => SendSnapshot(peer, senderId));
            return;
        }

        if (envelope.Type != ProtocolMessageType.HandshakeRequest)
        {
            return;
        }

        var request = HandshakeRequest.FromPayload(envelope.Payload);
        var response = ValidateHandshake(request);
        if (response.Accepted)
        {
            response.AssignedPlayerId = _nextPlayerId++;
            _liveSyncHost.RegisterPlayer(senderId, response.AssignedPlayerId);
            _snapshotHashes.RegisterPeer(senderId);
        }

        var responseType = response.Accepted ? ProtocolMessageType.HandshakeAccepted : ProtocolMessageType.HandshakeRejected;
        _transport?.Send(peer, new ProtocolEnvelope(responseType, NextSequence(), response.ToPayload()));
        if (!response.Accepted || !response.SnapshotRequired || _hostSnapshot == null)
        {
            return;
        }

        _snapshotHashes.ExpectSnapshot(senderId, _hostSnapshot.Manifest.SnapshotId);
        SendSnapshot(peer, senderId);

        _log($"Sent snapshot {_hostSnapshot.Manifest.SnapshotId} to {request.PlayerName} ({_hostSnapshot.Manifest.ChunkCount} chunks).");
    }

    private void HandleHostRelayMessage(string connectionId, ProtocolEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return;
        }

        if (envelope.Type == ProtocolMessageType.CursorPresence)
        {
            if (_readyPeers.Contains(connectionId)) ReceiveRemoteCursor(envelope);
            return;
        }

        if (envelope.Type == ProtocolMessageType.PlayerIntent)
        {
            if (_worldSession && !_readyPeers.Contains(connectionId)) return;
            AcceptAndBroadcastIntent(connectionId, envelope, reason => SendRelayRejection(connectionId, reason));
            return;
        }

        if (envelope.Type == ProtocolMessageType.StateHash)
        {
            CheckClientStateHash(connectionId, envelope, authoritative => _relayTransport?.SendToClient(connectionId, authoritative));
            return;
        }

        if (envelope.Type == ProtocolMessageType.SnapshotStateHash)
        {
            CheckSnapshotStateHash(connectionId, envelope, () => SendRelaySnapshot(connectionId));
            return;
        }

        if (_worldSession && envelope.Type == ProtocolMessageType.WorldRefreshRequest)
        {
            if (envelope.Payload.Length == 0 && _readyPeers.Contains(connectionId)) RequestConstructionUpdate();
            return;
        }

        if (envelope.Type != ProtocolMessageType.HandshakeRequest)
        {
            return;
        }

        if (_worldSession)
        {
            HandshakeRequest worldRequest;
            try
            {
                worldRequest = HandshakeRequest.FromPayload(envelope.Payload);
            }
            catch (Exception)
            {
                var rejected = new HandshakeResponse { Reason = "The world join request was invalid." };
                _relayTransport?.SendToClient(connectionId,
                    new ProtocolEnvelope(ProtocolMessageType.HandshakeRejected, NextSequence(), rejected.ToPayload()));
                return;
            }
            HandleWorldHandshake(connectionId, worldRequest);
            return;
        }

        var request = HandshakeRequest.FromPayload(envelope.Payload);
        var response = ValidateHandshake(request);
        if (response.Accepted)
        {
            response.AssignedPlayerId = _nextPlayerId++;
            _liveSyncHost.RegisterPlayer(connectionId, response.AssignedPlayerId);
            _snapshotHashes.RegisterPeer(connectionId);
        }

        var responseType = response.Accepted ? ProtocolMessageType.HandshakeAccepted : ProtocolMessageType.HandshakeRejected;
        _relayTransport?.SendToClient(connectionId, new ProtocolEnvelope(responseType, NextSequence(), response.ToPayload()));
        if (!response.Accepted || !response.SnapshotRequired || _hostSnapshot == null)
        {
            return;
        }

        _snapshotHashes.ExpectSnapshot(connectionId, _hostSnapshot.Manifest.SnapshotId);
        SendRelaySnapshot(connectionId);

        _relayPlayerNames[connectionId] = request.PlayerName;
        _state.SetPlayers(new[] { "Host" }.Concat(_relayPlayerNames.Values));
        _log($"Sent relay snapshot {_hostSnapshot.Manifest.SnapshotId} to {request.PlayerName} ({_hostSnapshot.Manifest.ChunkCount} chunks).");
    }

    private void HandleClientMessage(NetPeer peer, ProtocolEnvelope envelope)
    {
        HandleClientEnvelope(envelope);
    }

    private void HandleClientRelayMessage(ProtocolEnvelope envelope)
    {
        HandleClientEnvelope(envelope);
    }

    private void HandleClientEnvelope(ProtocolEnvelope envelope)
    {
        if (_worldSession && _worldFailure != null) return;
        switch (envelope.Type)
        {
            case ProtocolMessageType.WorldClock:
                ReadWorldClock(envelope);
                break;
            case ProtocolMessageType.WorldConstruction:
                ReadConstructionUpdate(envelope);
                break;
            case ProtocolMessageType.CursorPresence:
                ReceiveRemoteCursor(envelope);
                break;
            case ProtocolMessageType.HandshakeAccepted:
            {
                var response = HandshakeResponse.FromPayload(envelope.Payload);
                if (_worldSession && (_localPlayerId != 0 || !response.Accepted || !response.SnapshotRequired ||
                    response.AssignedPlayerId < 2 || response.HostSaveHash.Length != 64 || !response.HostSaveHash.All(Uri.IsHexDigit)))
                {
                    FailWorld("The host sent an invalid world handshake.");
                    return;
                }

                _localPlayerId = response.AssignedPlayerId;
                _expectedHostSaveHash = response.HostSaveHash;
                if (_worldSession)
                {
                    _hostName = string.IsNullOrWhiteSpace(response.HostName) ? "Host" : response.HostName;
                    ExtendProgressDeadline();
                    _state.SetStatus(SessionStatus.Joining, "Receiving your friend’s sandbox…");
                    break;
                }

                var message = response.SnapshotRequired
                    ? $"Accepted as player {response.AssignedPlayerId}; save differs, resyncing"
                    : $"Accepted as player {response.AssignedPlayerId}; save hash verified";
                _state.SetStatus(SessionStatus.Connected, message);
                break;
            }
            case ProtocolMessageType.HandshakeRejected:
            {
                var response = HandshakeResponse.FromPayload(envelope.Payload);
                if (_worldSession) FailWorld(response.Reason);
                else _state.SetError(response.Reason);
                break;
            }
            case ProtocolMessageType.SnapshotManifest:
            {
                try
                {
                    var manifest = SnapshotManifest.FromPayload(envelope.Payload);
                    if (_worldSession)
                    {
                        if (_localPlayerId == 0 || _guestReady || _initialLoadScheduled || _snapshotReceiver.Manifest != null ||
                            !StringComparer.OrdinalIgnoreCase.Equals(manifest.Sha256, _expectedHostSaveHash))
                            throw new InvalidDataException("Unexpected sandbox snapshot.");
                    }
                    _snapshotReceiver.Begin(manifest);
                    if (_worldSession) ExtendProgressDeadline();
                    _state.SetStatus(_worldSession ? SessionStatus.Joining : SessionStatus.Connected, $"Receiving sandbox 0/{manifest.ChunkCount}");
                }
                catch (Exception ex)
                {
                    RejectSnapshotTransfer(ex.Message);
                }

                break;
            }
            case ProtocolMessageType.SnapshotChunk:
            {
                try
                {
                    var chunk = SnapshotChunk.FromPayload(envelope.Payload);
                    var package = _snapshotReceiver.Add(chunk);
                    if (_worldSession) ExtendProgressDeadline();
                    if (package == null)
                    {
                        var manifest = _snapshotReceiver.Manifest!;
                        _state.SetStatus(
                            _worldSession ? SessionStatus.Joining : SessionStatus.Connected,
                            $"Receiving sandbox {_snapshotReceiver.ReceivedChunkCount}/{manifest.ChunkCount}");
                    }
                    else
                    {
                        FinishSnapshot(package);
                    }
                }
                catch (Exception ex)
                {
                    RejectSnapshotTransfer(ex.Message);
                }

                break;
            }
            case ProtocolMessageType.AcceptedCommand:
                if (_worldSession && !CanSyncWorld)
                    DeferWorldMessage(envelope);
                else
                    ApplyAcceptedCommand(envelope);
                break;
            case ProtocolMessageType.StateHash:
                CompareAuthoritativeStateHash(envelope);
                break;
            case ProtocolMessageType.TextStatus:
            {
                var message = Encoding.UTF8.GetString(envelope.Payload);
                if (message.StartsWith("live-sync-rejected: ", StringComparison.Ordinal))
                {
                    if (_worldSession) _state.SetNotice(message.Substring("live-sync-rejected: ".Length));
                    else _state.SetError(message.Substring("live-sync-rejected: ".Length));
                }
                else
                {
                    _log($"Host status: {message}");
                }

                break;
            }
        }
    }

    private void DeferWorldMessage(ProtocolEnvelope envelope)
    {
        if (_localPlayerId == 0) return;
        if (_deferredWorldMessages.Count >= MaxDeferredWorldMessages || envelope.Payload.Length > MaxDeferredWorldBytes - _deferredWorldBytes)
        {
            FailWorld("Too many changes arrived while loading the sandbox. Rejoin to catch up.");
            return;
        }

        _deferredWorldMessages.Enqueue(envelope);
        _deferredWorldBytes += envelope.Payload.Length;
    }

    private void FinishSnapshot(SnapshotPackage package)
    {
        try
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(package.Manifest.Sha256, _expectedHostSaveHash))
            {
                throw new InvalidDataException(
                    $"Snapshot save hash {package.Manifest.Sha256} does not match the hash announced during the handshake.");
            }

            if (_worldSession)
            {
                StartSnapshotUnpacking(package);
                return;
            }

            var saveBytes = SnapshotService.Reassemble(package.Manifest, package.Chunks);
            SendSnapshotStateHash(new StateHashReport { SnapshotId = package.Manifest.SnapshotId, SaveHash = package.Manifest.Sha256 });

            var userFolder = OutlandersSaveLocator.FindUserFolder();
            if (userFolder == null)
            {
                throw new DirectoryNotFoundException("Outlanders user save folder was not found.");
            }

            var registered = MultiplayerSaveRegistrar.Register(userFolder, saveBytes);
            var fileName = Path.GetFileName(registered.Path);
            _state.SetStatus(SessionStatus.Connected, $"Host world registered as {fileName}");
            _state.SetRequiredAction($"Main Menu > Sandbox > Load > select {fileName}");
            _log($"Received snapshot {package.Manifest.SnapshotId}; registered multiplayer save {registered.Path}");
        }
        catch (Exception ex)
        {
            RejectSnapshotTransfer(ex.Message);
        }
    }

    private void RejectSnapshotTransfer(string reason)
    {
        var message = $"Snapshot transfer rejected: {reason}";
        _snapshotReceiver.Reset();
        if (_worldSession) FailWorld(message);
        else
        {
            Disconnect();
            _state.SetError(message);
        }
        _log(message);
    }

    private HandshakeResponse ValidateHandshake(HandshakeRequest request)
    {
        return HandshakeValidator.ValidateForHost(
            request,
            _sessionKey,
            _compatibility,
            _hostSnapshot?.Manifest.Sha256 ?? string.Empty);
    }

    private void SendSnapshot(NetPeer peer, string senderId)
    {
        if (_hostSnapshot == null) return;
        _transport?.Send(peer, new ProtocolEnvelope(ProtocolMessageType.SnapshotManifest, NextSequence(), _hostSnapshot.Manifest.ToPayload()));
        foreach (var chunk in _hostSnapshot.Chunks)
        {
            _transport?.Send(peer, new ProtocolEnvelope(ProtocolMessageType.SnapshotChunk, NextSequence(), chunk.ToPayload()));
        }

        _log($"Sent snapshot {_hostSnapshot.Manifest.SnapshotId} to {senderId}.");
    }

    private void SendRelaySnapshot(string connectionId)
    {
        if (_hostSnapshot == null) return;
        _relayTransport?.SendToClient(connectionId, new ProtocolEnvelope(ProtocolMessageType.SnapshotManifest, NextSequence(), _hostSnapshot.Manifest.ToPayload()));
        if (_relayTransport is SteamRelayTransport)
        {
            _steamSnapshotSend = new SnapshotSendCursor(connectionId, _hostSnapshot);
            return;
        }

        foreach (var chunk in _hostSnapshot.Chunks)
        {
            _relayTransport?.SendToClient(connectionId, new ProtocolEnvelope(ProtocolMessageType.SnapshotChunk, NextSequence(), chunk.ToPayload()));
        }

        _log($"Sent snapshot {_hostSnapshot.Manifest.SnapshotId} to relay client {connectionId}.");
    }

    private void CheckSnapshotStateHash(string senderId, ProtocolEnvelope envelope, Action resendSnapshot)
    {
        if (_steamSnapshotSend?.ConnectionId == senderId) return;

        StateHashReport report;
        try
        {
            report = StateHashReport.FromPayload(envelope.Payload);
            var expectedHash = _hostSnapshot?.Manifest.Sha256 ?? string.Empty;
            var decision = _snapshotHashes.Evaluate(senderId, report, expectedHash, out var reason);
            switch (decision)
            {
                case SnapshotHashDecision.Verified:
                    if (_worldSession && _joiningPeer == senderId)
                    {
                        _joiningPeer = null;
                        _readyPeers.Add(senderId);
                        UpdateHostPlayers();
                        ConstructionUpdateRequested?.Invoke();
                    }
                    if (_worldSession && _readyPeers.Contains(senderId)) _hostSnapshot = null;
                    _log($"Client {senderId} verified snapshot {report.SnapshotId} with save hash {report.SaveHash}.");
                    return;
                case SnapshotHashDecision.Resend:
                    _log($"Client {senderId} reported a mismatched save hash; sending one targeted retry.");
                    resendSnapshot();
                    return;
                case SnapshotHashDecision.RetryExhausted:
                case SnapshotHashDecision.Rejected:
                    _log($"Rejected snapshot hash from {senderId}: {reason}");
                    return;
            }
        }
        catch (Exception ex)
        {
            _log($"Rejected snapshot hash from {senderId}: {ex.Message}");
        }
    }

    private void SendSnapshotStateHash(StateHashReport report)
    {
        var envelope = new ProtocolEnvelope(ProtocolMessageType.SnapshotStateHash, NextSequence(), report.ToPayload());
        _transport?.SendToServer(envelope);
        _relayTransport?.Send(envelope);
    }

    private string GetLocalSaveHash()
    {
        try
        {
            RefreshHostingSaveSelection();
            var path = _selectedHostingSavePath;
            return path == null ? string.Empty : OutlandersSaveLocator.HashSaveFile(path);
        }
        catch (Exception ex)
        {
            _log($"Could not hash the local save before joining: {ex.Message}");
            return string.Empty;
        }
    }

    private bool EnsureRuntimeCompatibility()
    {
        if (_captureNativeCompatibility || !_compatibility.IsComplete)
            _compatibility = RuntimeCompatibilityProvider.Capture();
        if (_compatibility.IsComplete) return true;
        _state.SetError("Could not determine the running Outlanders build, Unity runtime, or mod version.");
        return false;
    }

    private bool TrySetSessionKey(string sessionKey, string operation)
    {
        var normalized = (sessionKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            _state.SetError($"{operation} requires a non-empty session key.");
            return false;
        }

        _sessionKey = normalized;
        return true;
    }

    private bool AcceptAndBroadcastIntent(string senderId, ProtocolEnvelope envelope, Action<string> reject)
    {
        if (!_liveSyncHost.TryAcceptIntent(senderId, envelope, out var command, out var rejection) || command == null)
        {
            _log($"Rejected player intent from {senderId}: {rejection}");
            reject(rejection);
            return false;
        }

        foreach (var validator in PlayerIntentValidating?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                var validationError = ((Func<CommandEnvelope, string?>)validator)(command);
                if (!string.IsNullOrWhiteSpace(validationError))
                {
                    _log($"Rejected player intent from {senderId}: {validationError}");
                    reject(validationError);
                    return false;
                }
            }
            catch (Exception ex)
            {
                var validationError = $"Gameplay validation failed: {ex.Message}";
                _log($"Rejected player intent from {senderId}: {validationError}");
                reject(validationError);
                return false;
            }
        }

        if (!ApplyCommand(command, reject)) return false;
        var accepted = new ProtocolEnvelope(ProtocolMessageType.AcceptedCommand, NextSequence(), command.ToPayload());
        BroadcastToPeers(accepted);
        return true;
    }

    private void ApplyAcceptedCommand(ProtocolEnvelope envelope)
    {
        if (!_liveSyncClient.TryAcceptCommand(envelope, out var command, out var rejection, out var alreadySeen) || command == null)
        {
            _log($"Ignored accepted command: {rejection}");
            if (_worldSession && !alreadySeen) FailWorld("The host sent an invalid shared action. Rejoin to catch up.");
            return;
        }

        ApplyCommand(command, _worldSession ? error => HandleGuestCommandFailure(command, error) : null);
    }

    private void HandleGuestCommandFailure(CommandEnvelope command, string error)
    {
        try
        {
            var placements = command.CommandType switch
            {
                BuildPlacementIntent.CommandType => new[] { BuildPlacementIntent.FromJson(command.JsonPayload) },
                BuildPlacementBatchIntent.CommandType => BuildPlacementBatchIntent.FromJson(command.JsonPayload).Placements,
                _ => null
            };
            if (placements != null)
            {
                foreach (var placement in placements) _pendingConstructionRepairs.Add(BuildingAddress.From(placement));
                _state.SetNotice(ConstructionCatchUpNotice);
                if (!_initialLoadScheduled) _retryConstructionRefresh = !RequestWorldUpdates();
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Runtime.Serialization.SerializationException)
        {
            _log($"Couldn't recover the shared construction command: {ex.Message}");
        }

        if (command.CommandType is SitePriorityIntent.CommandType or RecycleIntent.CommandType or
            WorkerSlotIntent.CommandType or SimulationClockState.SpeedCommandType)
        {
            _log("A shared action is waiting for the host's next state update.");
            RequestConstructionRepair();
            return;
        }
        FailWorld($"A shared action could not be applied. Rejoin to catch up. {error}");
    }

    private bool ApplyCommand(CommandEnvelope command, Action<string>? reject)
    {
        foreach (var handler in ApplyingAcceptedCommand?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            var error = ((Func<CommandEnvelope, string?>)handler)(command);
            if (string.IsNullOrWhiteSpace(error)) continue;
            _log(error);
            if (reject != null) reject(error);
            else _state.SetNotice(error);
            return false;
        }

        AcceptedCommandReceived?.Invoke(command);
        _log($"Applied accepted command {command.CommandId} ({command.CommandType}) from player {command.PlayerId} at tick {command.SimulationTick}.");
        return true;
    }

    private void CheckClientStateHash(string senderId, ProtocolEnvelope envelope, Action<ProtocolEnvelope> sendAuthoritative)
    {
        if (!_liveSyncHost.TryCheckStateHash(
                senderId,
                envelope,
                out var report,
                out var divergent,
                out var expectedHash,
                out var rejection))
        {
            _log($"Rejected state hash from {senderId}: {rejection}");
            return;
        }

        if (!divergent || report == null)
        {
            return;
        }

        _log($"State divergence for player {report.PlayerId} at tick {report.SimulationTick}: client {report.Hash}, host {expectedHash}.");
        StateDivergenceDetected?.Invoke(report.SimulationTick, report.Hash, expectedHash);
        var authoritative = new SimulationStateHash
        {
            PlayerId = 1,
            SimulationTick = report.SimulationTick,
            Hash = expectedHash
        };
        sendAuthoritative(new ProtocolEnvelope(ProtocolMessageType.StateHash, NextSequence(), authoritative.ToPayload()));
    }

    private void CompareAuthoritativeStateHash(ProtocolEnvelope envelope)
    {
        if (!_liveSyncClient.TryCompareAuthoritativeStateHash(
                envelope,
                out var authoritative,
                out var divergent,
                out var localHash,
                out var rejection))
        {
            _log($"Ignored authoritative state hash: {rejection}");
            return;
        }

        if (!divergent || authoritative == null)
        {
            return;
        }

        var message = $"State divergence at tick {authoritative.SimulationTick}: local {localHash}, host {authoritative.Hash}.";
        _state.SetError(message);
        StateDivergenceDetected?.Invoke(authoritative.SimulationTick, localHash, authoritative.Hash);
    }

    private void InitializeHostLiveSync()
    {
        _isHost = true;
        _localPlayerId = 1;
        _liveSyncHost.RegisterPlayer(HostSenderId, _localPlayerId);
    }

    private void SendDirectRejection(NetPeer peer, string reason)
    {
        _transport?.Send(peer, RejectionEnvelope(reason));
    }

    private void SendRelayRejection(string connectionId, string reason)
    {
        _relayTransport?.SendToClient(connectionId, RejectionEnvelope(reason));
        if (_worldSession && _isHost && _readyPeers.Contains(connectionId)) RequestConstructionUpdate();
    }

    private ProtocolEnvelope RejectionEnvelope(string reason)
    {
        return new ProtocolEnvelope(
            ProtocolMessageType.TextStatus,
            NextSequence(),
            Encoding.UTF8.GetBytes($"live-sync-rejected: {reason}"));
    }

    private static string DirectSenderId(NetPeer peer)
    {
        return $"direct:{peer.Id}";
    }

    private uint NextSequence()
    {
        return _nextSequence++;
    }
}
