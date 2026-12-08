using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using OutlandersMultiplayer.Core.Relay;

namespace OutlandersMultiplayer.RelayServer;

public sealed class RelayServer
{
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultClientReadTimeout = TimeSpan.FromMinutes(2);

    private readonly int _port;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeSpan _clientReadTimeout;
    private readonly X509Certificate2? _serverCertificate;
    private readonly IPAddress _listenAddress;
    private readonly bool _allowInsecureLocalhost;
    private readonly ConcurrentDictionary<string, RelayRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private int _activeConnectionCount;

    public RelayServer(
        int port,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? clientReadTimeout = null,
        X509Certificate2? serverCertificate = null,
        IPAddress? listenAddress = null,
        bool allowInsecureLocalhost = false)
    {
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        _listenAddress = listenAddress ?? IPAddress.Any;
        if (allowInsecureLocalhost && !IPAddress.IsLoopback(_listenAddress))
        {
            throw new InvalidOperationException(
                "Plaintext relay mode may only listen on a loopback address. Bind explicitly to 127.0.0.1 or ::1.");
        }

        if (!allowInsecureLocalhost && serverCertificate == null)
        {
            throw new InvalidOperationException(
                "A TLS server certificate is required. Configure a certificate or explicitly enable loopback-only plaintext development mode.");
        }

        if (serverCertificate != null && !serverCertificate.HasPrivateKey)
        {
            throw new ArgumentException("The TLS server certificate must include its private key.", nameof(serverCertificate));
        }

        _port = port;
        _handshakeTimeout = ValidateTimeout(handshakeTimeout ?? DefaultHandshakeTimeout, nameof(handshakeTimeout));
        _clientReadTimeout = ValidateTimeout(clientReadTimeout ?? DefaultClientReadTimeout, nameof(clientReadTimeout));
        _serverCertificate = serverCertificate;
        _allowInsecureLocalhost = allowInsecureLocalhost;
    }

    public int ListeningPort { get; private set; }
    public int ActiveConnectionCount => Volatile.Read(ref _activeConnectionCount);

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var listener = new TcpListener(_listenAddress, _port);
        listener.Start();
        ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        Console.WriteLine(
            $"Outlanders relay listening on {_listenAddress}:{ListeningPort} " +
            $"({(_allowInsecureLocalhost ? "INSECURE LOOPBACK PLAINTEXT" : "TLS")}, " +
            $"handshake timeout {_handshakeTimeout.TotalSeconds:g}s, read timeout {_clientReadTimeout.TotalSeconds:g}s)");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var tcpClient = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = HandleClientAsync(tcpClient, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeConnectionCount);
        RelayConnection? connection = null;
        RelayRoom? joinedRoom = null;
        try
        {
            Stream stream = tcpClient.GetStream();
            if (!_allowInsecureLocalhost)
            {
                var tlsStream = new SslStream(stream, leaveInnerStreamOpen: false);
                await AuthenticateClientAsync(tlsStream, cancellationToken);
                stream = tlsStream;
            }

            connection = new RelayConnection(tcpClient, stream);
            var joinFrame = await RelayFrameReader.ReadAsync(
                connection.Stream,
                _handshakeTimeout,
                cancellationToken,
                "initial Join frame");
            if (joinFrame.Type != RelayFrameType.Join)
            {
                connection.Send(RelayFrame.Rejected("First relay frame must be Join."));
                return;
            }

            var join = RelayJoinRequest.FromPayload(joinFrame.Payload);
            var roomCode = NormalizeRoomCode(join.RoomCode);
            if (string.IsNullOrWhiteSpace(roomCode))
            {
                connection.Send(RelayFrame.Rejected("Room code is required."));
                return;
            }

            connection.PlayerName = join.PlayerName;
            connection.Role = join.Role;
            joinedRoom = JoinRoom(roomCode, connection, join, out var rejection);
            if (joinedRoom == null)
            {
                connection.Send(RelayFrame.Rejected(rejection));
                return;
            }

            Console.WriteLine($"{join.Role} '{join.PlayerName}' joined room {roomCode}");
            connection.Send(new RelayFrame(RelayFrameType.Status, System.Text.Encoding.UTF8.GetBytes("relay-connected")));

            while (connection.IsConnected)
            {
                var frame = await RelayFrameReader.ReadAsync(
                    connection.Stream,
                    _clientReadTimeout,
                    cancellationToken,
                    "client frame");
                if (frame.Type is RelayFrameType.Protocol or RelayFrameType.RoutedProtocol)
                {
                    joinedRoom.Forward(connection, frame);
                }
            }
        }
        catch (TimeoutException ex)
        {
            Console.WriteLine($"Relay client timed out: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException)
        {
        }
        catch (AuthenticationException ex)
        {
            Console.WriteLine($"Relay TLS authentication failed: {ex.GetBaseException().Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Relay connection error: {ex.Message}");
        }
        finally
        {
            if (connection != null && joinedRoom != null)
            {
                var displaced = joinedRoom.Leave(connection);
                RemoveRoomIfEmpty(joinedRoom);
                foreach (var guest in displaced)
                {
                    try { guest.Send(RelayFrame.Rejected("Host disconnected.")); }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
                    finally { guest.Dispose(); }
                }
            }

            connection?.Dispose();
            if (connection == null)
            {
                try { tcpClient.Close(); } catch { }
            }
            Interlocked.Decrement(ref _activeConnectionCount);
        }
    }

    private RelayRoom? JoinRoom(string code, RelayConnection connection, RelayJoinRequest request, out string rejection)
    {
        while (true)
        {
            var room = _rooms.GetOrAdd(code, static name => new RelayRoom(name));
            var result = room.TryJoin(connection, request, out rejection);
            if (result == RoomJoinResult.Joined) return room;

            RemoveRoomIfEmpty(room);
            if (result == RoomJoinResult.Rejected) return null;
        }
    }

    private void RemoveRoomIfEmpty(RelayRoom room)
    {
        if (room.TryRetireIfEmpty())
            _rooms.TryRemove(new KeyValuePair<string, RelayRoom>(room.Code, room));
    }

    private async Task AuthenticateClientAsync(SslStream tlsStream, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_handshakeTimeout);

        try
        {
            await tlsStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _serverCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out waiting for TLS authentication after {_handshakeTimeout.TotalSeconds:g} seconds.");
        }
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout, string parameterName)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Timeout must be positive and no longer than 24.8 days.");
        }

        return timeout;
    }

    private static string NormalizeRoomCode(string roomCode)
    {
        return new string((roomCode ?? string.Empty)
            .Trim()
            .Where(char.IsLetterOrDigit)
            .Take(32)
            .Select(char.ToUpperInvariant)
            .ToArray());
    }
}

internal static class RelayFrameReader
{
    private const int MaximumFrameLength = 8 * 1024 * 1024;

    public static async Task<RelayFrame> ReadAsync(
        Stream stream,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string operation)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            var lengthBytes = new byte[sizeof(int)];
            await ReadExactlyAsync(stream, lengthBytes, timeoutSource.Token);
            var length = BitConverter.ToInt32(lengthBytes, 0);
            if (length <= 0 || length > MaximumFrameLength)
            {
                throw new InvalidDataException("Relay frame length is invalid.");
            }

            var body = new byte[length];
            await ReadExactlyAsync(stream, body, timeoutSource.Token);

            using var completeFrame = new MemoryStream(sizeof(int) + length);
            completeFrame.Write(lengthBytes);
            completeFrame.Write(body);
            completeFrame.Position = 0;
            return RelayFrame.Read(completeFrame);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {operation} after {timeout.TotalSeconds:g} seconds.");
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var bytesRead = 0;
        while (bytesRead < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[bytesRead..], cancellationToken);
            if (count == 0)
            {
                throw new EndOfStreamException();
            }

            bytesRead += count;
        }
    }
}

internal enum RoomJoinResult
{
    Joined,
    Rejected,
    Retired
}

internal sealed class RelayRoom
{
    private readonly object _sync = new();
    private readonly Dictionary<string, RelayConnection> _clients = new(StringComparer.Ordinal);
    private RelayConnection? _host;
    private string _sessionKey = string.Empty;
    private bool _retired;

    public RelayRoom(string code)
    {
        Code = code;
    }

    public string Code { get; }

    public bool TryRetireIfEmpty()
    {
        lock (_sync)
        {
            // A join that already obtained this reference must retry once it is retired.
            if (_host != null || _clients.Count != 0) return false;
            _retired = true;
            return true;
        }
    }

    public RoomJoinResult TryJoin(RelayConnection connection, RelayJoinRequest join, out string rejection)
    {
        lock (_sync)
        {
            rejection = string.Empty;
            if (_retired) return RoomJoinResult.Retired;

            if (join.Role == RelayRole.Host)
            {
                if (_host != null)
                {
                    rejection = "Room already has a host.";
                    return RoomJoinResult.Rejected;
                }

                _host = connection;
                _sessionKey = join.SessionKey ?? string.Empty;
                return RoomJoinResult.Joined;
            }

            if (_host == null)
            {
                rejection = "Room host is not connected yet.";
                return RoomJoinResult.Rejected;
            }

            if (_sessionKey != (join.SessionKey ?? string.Empty))
            {
                rejection = "Session key is incorrect.";
                return RoomJoinResult.Rejected;
            }

            _clients.Add(connection.ConnectionId, connection);
            return RoomJoinResult.Joined;
        }
    }

    public void Forward(RelayConnection sender, RelayFrame frame)
    {
        lock (_sync)
        {
            if (sender == _host)
            {
                var recipients = RelayRouting.SelectHostRecipients(frame, _clients.Keys);
                var clientFrame = RelayRouting.ForClient(frame);
                foreach (var connectionId in recipients)
                {
                    if (_clients.TryGetValue(connectionId, out var client))
                    {
                        client.Send(clientFrame);
                    }
                }
            }
            else if (_clients.ContainsKey(sender.ConnectionId))
            {
                if (frame.Type != RelayFrameType.Protocol)
                {
                    sender.Send(RelayFrame.Rejected("Clients may not supply relay routing metadata."));
                    return;
                }

                _host?.Send(RelayRouting.FromClient(sender.ConnectionId, frame));
            }
        }
    }

    public RelayConnection[] Leave(RelayConnection connection)
    {
        lock (_sync)
        {
            if (connection == _host)
            {
                _host = null;
                var displaced = _clients.Values.ToArray();
                _clients.Clear();
                return displaced;
            }

            _clients.Remove(connection.ConnectionId);
            return Array.Empty<RelayConnection>();
        }
    }
}

internal sealed class RelayConnection : IDisposable
{
    private readonly TcpClient _client;
    private readonly object _sendLock = new();

    public RelayConnection(TcpClient client, Stream stream)
    {
        _client = client;
        _client.NoDelay = true;
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public Stream Stream { get; }
    public string ConnectionId { get; } = Guid.NewGuid().ToString("N");
    public RelayRole Role { get; set; }
    public string PlayerName { get; set; } = string.Empty;
    public bool IsConnected => _client.Connected;

    public void Send(RelayFrame frame)
    {
        lock (_sendLock)
        {
            RelayFrame.Write(Stream, frame);
        }
    }

    public void Dispose()
    {
        try { Stream.Dispose(); } catch { }
        try { _client.Close(); } catch { }
    }
}
