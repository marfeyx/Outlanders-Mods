using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Core.Relay;
using OutlandersMultiplayer.Core.Snapshots;
using Api = OutlandersMultiplayer.Mod.Networking.SteamNetworkingApi;

namespace OutlandersMultiplayer.Mod.Networking;

public sealed class SteamRelayTransport : IRelayTransport
{
    private const int VirtualPort = 451;
    private const int MaxConnections = 4;
    private const int MaxQueuedBytes = SnapshotLimits.MaxCompressedBytes + 1024 * 1024;
    private const int MessagesPerPoll = 32;
    private const int SessionClosed = 1001;
    private const int SessionFull = 1002;
    private const int InvitationRejected = 1003;
    private const int JoinExpired = 1004;
    private const int InvalidPacket = 2001;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan InviteTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(75);
    private static readonly Api.ConnectionStatusCallback NativeCallback = OnConnectionChanged;
    private static volatile SteamRelayTransport? _active;

    private readonly ConcurrentQueue<Api.ConnectionChange> _changes = new();
    private readonly Dictionary<uint, Peer> _peers = new();
    private IntPtr _sockets;
    private IntPtr _utils;
    private uint _listener;
    private Peer? _host;
    private bool _hosting;
    private bool _disposed;
    private long _startedAt;

    public event Action? Connected;
    public event Action<string>? ConnectionFailed;
    public event Action<string>? Disconnected;
    public event Action<string, ProtocolEnvelope>? MessageReceived;
    public event Action<string>? StatusReceived;
    public event Action<string>? Rejected;
    public event Action<string>? ClientDisconnected;

    public bool IsConnecting { get; private set; }
    public bool IsRunning { get; private set; }
    public ulong LocalSteamId { get; private set; }
    public string PlayerName { get; private set; } = string.Empty;

    public void Host()
    {
        Start();
        try
        {
            _hosting = true;
            var option = CallbackOption();
            _listener = Api.Listen(_sockets, VirtualPort, 1, ref option);
            if (_listener == 0) throw new InvalidOperationException("Steam could not open the shared world.");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Join(ulong steamId)
    {
        if (!SteamInviteCode.IsIndividualSteamId(steamId)) throw new ArgumentException("This world code has an invalid host.", nameof(steamId));
        Start();
        try
        {
            if (steamId == LocalSteamId) throw new InvalidOperationException("Ask your friend to join using a different Steam account.");

            var target = new Api.Identity();
            Api.SetSteamId(ref target, steamId);
            var option = CallbackOption();
            var connection = Api.Connect(_sockets, ref target, VirtualPort, 1, ref option);
            if (connection == 0) throw new InvalidOperationException("Steam could not start joining this world.");

            _host = new Peer(connection);
            _peers.Add(connection, _host);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SteamRelayTransport));
        Stop();
        if (_active != null) throw new InvalidOperationException("A Steam world connection is already open.");

        try
        {
            var user = Api.User();
            if (user == IntPtr.Zero || !Api.IsLoggedOn(user))
            {
                throw new InvalidOperationException("Start Outlanders from Steam and make sure Steam is online.");
            }

            LocalSteamId = Api.GetSteamId(user);
            if (!SteamInviteCode.IsIndividualSteamId(LocalSteamId))
            {
                throw new InvalidOperationException("Steam did not return a signed-in player account.");
            }

            var friends = Api.Friends();
            var personaName = friends == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Api.GetPersonaName(friends));
            PlayerName = FitPlayerName(personaName);

            _sockets = Api.Sockets();
            _utils = Api.Utils();
            if (_sockets == IntPtr.Zero || _utils == IntPtr.Zero)
            {
                throw new InvalidOperationException("Steam multiplayer is unavailable. Restart Outlanders from Steam and try again.");
            }

            Api.InitRelay(_utils);
            Api.InitAuthentication(_sockets);
            _startedAt = Stopwatch.GetTimestamp();
            IsConnecting = true;
            _active = this;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Stop();
            throw new InvalidOperationException("Steam multiplayer is unavailable in this Outlanders installation.", ex);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Poll()
    {
        if (_sockets == IntPtr.Zero) return;

        Api.RunCallbacks(_sockets);
        if (_hosting && IsConnecting)
        {
            var relay = Api.GetRelayStatus(_utils, IntPtr.Zero);
            var auth = Api.GetAuthenticationStatus(_sockets, IntPtr.Zero);
            if (relay == Api.Ready && auth == Api.Ready)
            {
                IsConnecting = false;
                IsRunning = true;
                Connected?.Invoke();
                StatusReceived?.Invoke("Steam relay ready.");
            }
            else if (HasElapsed(_startedAt, ConnectTimeout))
            {
                StatusReceived?.Invoke($"Steam readiness timed out (relay {relay}, authentication {auth}).");
                FailStart("Steam multiplayer is unavailable right now. Check that Steam is online and try again.");
                return;
            }
        }

        while (_sockets != IntPtr.Zero && _changes.TryDequeue(out var change)) HandleChange(change);
        if (_sockets == IntPtr.Zero) return;

        if (!_hosting && IsConnecting && HasElapsed(_startedAt, ConnectTimeout))
        {
            FailStart("The world didn't respond. Check that your friend is still hosting and ask for their current code.");
            return;
        }

        if (_peers.Count == 0) return;
        foreach (var peer in _peers.Values.ToArray())
        {
            if (!_peers.ContainsKey(peer.Handle)) continue;
            if (peer.CloseReason != 0)
            {
                Remove(peer, peer.CloseReason);
                continue;
            }

            var invitationExpired = peer.HandshakeSeen
                ? HasElapsed(peer.InviteReceivedAt, AdmissionTimeout)
                : HasElapsed(peer.CreatedAt, InviteTimeout);
            if (_hosting && !peer.Admitted && invitationExpired)
            {
                Remove(peer, InvitationRejected);
                continue;
            }

            if (!peer.Connected) continue;
            Receive(peer);
            if (!_peers.ContainsKey(peer.Handle)) continue;
            Flush(peer);
        }
    }

    public void Send(ProtocolEnvelope envelope)
    {
        if (!IsRunning) return;
        var bytes = ProtocolSerializer.Pack(envelope);
        if (_hosting)
        {
            foreach (var peer in _peers.Values.ToArray())
            {
                if (peer.Admitted) Enqueue(peer, envelope.Type, bytes);
            }
        }
        else if (_host != null)
        {
            Enqueue(_host, envelope.Type, bytes);
        }
    }

    internal bool HasConstructionQueueCapacity(string connectionId) =>
        GetGuestQueuedBytes(connectionId) is < 128 * 1024;

    internal int? GetGuestQueuedBytes(string connectionId) =>
        FindGuest(connectionId) is { Admitted: true, Connected: true, CloseReason: 0 } peer ? peer.Outgoing.QueuedBytes : null;

    public void SendToClient(string connectionId, ProtocolEnvelope envelope)
    {
        if (FindGuest(connectionId) is not { } peer) return;

        if (envelope.Type == ProtocolMessageType.HandshakeAccepted) peer.Admitted = true;
        if (envelope.Type == ProtocolMessageType.HandshakeRejected)
        {
            peer.RejectionSentAt = Stopwatch.GetTimestamp();
        }

        if (peer.Admitted || peer.RejectionSentAt != 0)
        {
            Enqueue(peer, envelope.Type, ProtocolSerializer.Pack(envelope));
        }
    }

    internal void SendCursor(ProtocolEnvelope envelope, string? connectionId)
    {
        if (!IsRunning) return;
        var peer = _hosting ? FindGuest(connectionId) : _host;
        if (_hosting && peer?.Admitted != true) return;

        if (peer == null || !peer.Connected || peer.CloseReason != 0) return;
        // Let Steam drop samples when the wire is congested. A reliable update
        // waiting for the next game poll can share a frame with a cursor sample.
        var bytes = ProtocolSerializer.Pack(envelope);
        _ = Api.Send(_sockets, peer.Handle, bytes, (uint)bytes.Length, Api.SendUnreliableNoDelay, IntPtr.Zero);
    }

    internal bool HasQueuedSnapshotPackets(string connectionId) => FindGuest(connectionId)?.Outgoing.HasSnapshotPackets == true;

    internal void ExpireJoin(string connectionId)
    {
        if (FindGuest(connectionId) is { CloseReason: 0 } peer) peer.CloseReason = JoinExpired;
    }

    private Peer? FindGuest(string? connectionId) =>
        _hosting && uint.TryParse(connectionId, NumberStyles.None, CultureInfo.InvariantCulture, out var handle)
            && _peers.TryGetValue(handle, out var peer) ? peer : null;

    public void Stop()
    {
        if (_sockets != IntPtr.Zero)
        {
            foreach (var peer in _peers.Values) Close(peer.Handle, SessionClosed);
            if (_listener != 0) Api.CloseListener(_sockets, _listener);
        }

        if (ReferenceEquals(_active, this)) _active = null;
        _peers.Clear();
        while (_changes.TryDequeue(out _)) { }
        _sockets = IntPtr.Zero;
        _utils = IntPtr.Zero;
        _listener = 0;
        _host = null;
        _hosting = false;
        IsConnecting = false;
        IsRunning = false;
        LocalSteamId = 0;
        PlayerName = string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
    }

    private void HandleChange(Api.ConnectionChange change)
    {
        if (change.State == Api.ConnectionState.Connecting && _listener != 0 && change.ListenSocket == _listener)
        {
            if (_peers.ContainsKey(change.Connection)) return;
            if (_peers.Count >= MaxConnections)
            {
                Close(change.Connection, SessionFull);
            }
            else if (Api.Accept(_sockets, change.Connection) == Api.ResultOk)
            {
                _peers.Add(change.Connection, new Peer(change.Connection));
            }
            else
            {
                Close(change.Connection, SessionClosed);
            }

            return;
        }

        if (!_peers.TryGetValue(change.Connection, out var peer)) return;
        switch (change.State)
        {
            case Api.ConnectionState.Connected:
                peer.Connected = true;
                if (ReferenceEquals(peer, _host) && IsConnecting)
                {
                    IsConnecting = false;
                    IsRunning = true;
                    Connected?.Invoke();
                }
                break;
            case Api.ConnectionState.ClosedByPeer:
            case Api.ConnectionState.ProblemDetectedLocally:
                StatusReceived?.Invoke($"Steam peer disconnected ({change.State}, reason {change.EndReason}).");
                if (ReferenceEquals(peer, _host))
                {
                    var failedToConnect = IsConnecting;
                    var invitationRejection = change.State == Api.ConnectionState.ClosedByPeer && change.EndReason == InvitationRejected
                        ? ReadFinalInvitationRejection(peer)
                        : null;
                    Stop();
                    if (change.EndReason == SessionFull) Rejected?.Invoke("That world is full.");
                    else if (change.EndReason == InvitationRejected) Rejected?.Invoke(invitationRejection ?? "That world code is no longer valid. Ask the host for their current code.");
                    else if (change.EndReason == JoinExpired) Rejected?.Invoke("The sandbox took too long to load. Try joining again.");
                    else if (failedToConnect) ConnectionFailed?.Invoke("Couldn't reach the world. Ask your friend to check that they're still hosting.");
                    else Disconnected?.Invoke("The connection to the host ended.");
                }
                else
                {
                    Remove(peer, SessionClosed);
                }
                break;
        }
    }

    private void Receive(Peer peer)
    {
        for (var i = 0; i < MessagesPerPoll && _peers.ContainsKey(peer.Handle); i++)
        {
            ProtocolEnvelope? envelope;
            try
            {
                envelope = ReadEnvelope(peer);
                if (envelope == null) return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Remove(peer, InvalidPacket);
                return;
            }

            if (_hosting)
            {
                if (!peer.Admitted && envelope.Type != ProtocolMessageType.HandshakeRequest)
                {
                    Remove(peer, InvitationRejected);
                    return;
                }
                if (envelope.Type == ProtocolMessageType.HandshakeRequest && peer.HandshakeSeen) continue;
                if (!peer.HandshakeSeen) peer.InviteReceivedAt = Stopwatch.GetTimestamp();
            }

            try
            {
                MessageReceived?.Invoke(_hosting ? peer.Id : string.Empty, envelope);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Remove(peer, InvalidPacket);
                return;
            }
        }
    }

    private string? ReadFinalInvitationRejection(Peer peer)
    {
        // A reliable rejection and its close callback can reach the same game poll.
        // Steam discards unread messages when we release the connection handle.
        try
        {
            for (var i = 0; i < MessagesPerPoll; i++)
            {
                var envelope = ReadEnvelope(peer);
                if (envelope == null) break;
                if (envelope.Type != ProtocolMessageType.HandshakeRejected) continue;

                var rejection = HandshakeResponse.FromPayload(envelope.Payload);
                if (!rejection.Accepted && !string.IsNullOrWhiteSpace(rejection.Reason)) return rejection.Reason;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            // The close reason can still provide a useful fallback.
        }

        return null;
    }

    private ProtocolEnvelope? ReadEnvelope(Peer peer)
    {
        if (Api.Receive(_sockets, peer.Handle, out var message, 1) <= 0) return null;

        try
        {
            var header = Marshal.PtrToStructure<Api.MessageHeader>(message);
            var limit = _hosting && !peer.Admitted ? 4096 : Api.MaxMessageBytes;
            if (header.Size <= 0 || header.Size > limit) throw new InvalidDataException("Invalid Steam multiplayer message size.");
            var bytes = new byte[header.Size];
            Marshal.Copy(header.Data, bytes, 0, bytes.Length);
            return ProtocolSerializer.Unpack(bytes);
        }
        finally
        {
            Api.ReleaseMessage(message);
        }
    }

    private void Enqueue(Peer peer, ProtocolMessageType type, byte[] bytes)
    {
        if (peer.CloseReason != 0) return;
        if (bytes.Length > Api.MaxMessageBytes || peer.Outgoing.QueuedBytes > MaxQueuedBytes - bytes.Length)
        {
            peer.CloseReason = InvalidPacket;
            return;
        }

        peer.Outgoing.Enqueue(type, bytes);
    }

    private void Flush(Peer peer)
    {
        for (var i = 0; i < MessagesPerPoll && peer.Outgoing.TryPeek(out var bytes); i++)
        {
            var result = Api.Send(_sockets, peer.Handle, bytes, (uint)bytes.Length, Api.SendReliableNoNagle, IntPtr.Zero);
            if (result == Api.ResultLimitExceeded) return;
            if (result != Api.ResultOk)
            {
                Remove(peer, InvalidPacket);
                return;
            }

            peer.Outgoing.MarkSent();
        }

        // Give the guest time to read a detailed version or invite rejection before closing.
        if (peer.RejectionSentAt != 0 && HasElapsed(peer.RejectionSentAt, TimeSpan.FromSeconds(2)))
        {
            Remove(peer, InvitationRejected);
        }
    }

    private void Remove(Peer peer, int reason)
    {
        if (ReferenceEquals(_host, peer))
        {
            Stop();
            Disconnected?.Invoke("The host connection could not carry the world data.");
            return;
        }

        _peers.Remove(peer.Handle);
        Close(peer.Handle, reason);
        if (peer.HandshakeSeen) ClientDisconnected?.Invoke(peer.Id);
    }

    private void FailStart(string reason)
    {
        Stop();
        ConnectionFailed?.Invoke(reason);
    }

    private void Close(uint handle, int reason) => Api.CloseConnection(_sockets, handle, reason, IntPtr.Zero, false);

    private static bool HasElapsed(long startedAt, TimeSpan duration) =>
        (Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency >= duration.TotalSeconds;

    private static string FitPlayerName(string? personaName)
    {
        if (string.IsNullOrWhiteSpace(personaName)) return "Steam player";

        Span<byte> bytes = stackalloc byte[ProtocolConstants.MaxPlayerNameBytes];
        Encoding.UTF8.GetEncoder().Convert(personaName.AsSpan(), bytes, flush: true, out _, out var written, out _);
        return Encoding.UTF8.GetString(bytes.Slice(0, written));
    }

    private static Api.Option CallbackOption() => new()
    {
        Key = 201, // k_ESteamNetworkingConfig_Callback_ConnectionStatusChanged
        DataType = 5, // k_ESteamNetworkingConfig_Ptr
        Value = Marshal.GetFunctionPointerForDelegate(NativeCallback)
    };

    private static void OnConnectionChanged(IntPtr info) =>
        _active?._changes.Enqueue(Marshal.PtrToStructure<Api.ConnectionChange>(info));

    private sealed class Peer
    {
        public Peer(uint handle)
        {
            Handle = handle;
            Id = handle.ToString(CultureInfo.InvariantCulture);
        }

        public uint Handle { get; }
        public string Id { get; }
        public long CreatedAt { get; } = Stopwatch.GetTimestamp();
        public bool Admitted { get; set; }
        public bool Connected { get; set; }
        public bool HandshakeSeen => InviteReceivedAt != 0;
        public long InviteReceivedAt { get; set; }
        public long RejectionSentAt { get; set; }
        public int CloseReason { get; set; }
        public SteamSendQueue Outgoing { get; } = new();
    }
}
