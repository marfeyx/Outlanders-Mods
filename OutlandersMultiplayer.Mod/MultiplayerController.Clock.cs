using System;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod;

public sealed partial class MultiplayerController
{
    internal event Action<SimulationClockState>? WorldClockReceived;
    internal bool HasClockRecipient => _worldSession && _isHost && _readyPeers.Count != 0;

    internal void PublishWorldClock(SimulationClockState state)
    {
        if (!HasClockRecipient) return;
        var envelope = new ProtocolEnvelope(ProtocolMessageType.WorldClock, NextSequence(), state.ToPayload());
        foreach (var peer in _readyPeers)
            _relayTransport?.SendToClient(peer, envelope);
    }

    private void ReadWorldClock(ProtocolEnvelope envelope)
    {
        if (IsWorldGuest)
            WorldClockReceived?.Invoke(SimulationClockState.FromPayload(envelope.Payload));
    }
}
