using System;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Core.Relay;

public interface IRelayTransport : IDisposable
{
    event Action? Connected;
    event Action<string>? ConnectionFailed;
    event Action<string>? Disconnected;
    event Action<string, ProtocolEnvelope>? MessageReceived;
    event Action<string>? StatusReceived;
    event Action<string>? Rejected;

    bool IsConnecting { get; }
    bool IsRunning { get; }

    void Poll();
    void Send(ProtocolEnvelope envelope);
    void SendToClient(string connectionId, ProtocolEnvelope envelope);
    void Stop();
}
