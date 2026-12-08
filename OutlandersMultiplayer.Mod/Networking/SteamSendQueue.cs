using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Networking;

internal sealed class SteamSendQueue
{
    private readonly Queue<byte[]> _packets = new();
    private int _packetsThroughLastSnapshot;

    public int QueuedBytes { get; private set; }
    public bool HasSnapshotPackets => _packetsThroughLastSnapshot != 0;

    public void Enqueue(ProtocolMessageType type, byte[] packet)
    {
        _packets.Enqueue(packet);
        QueuedBytes += packet.Length;

        // Record the last snapshot packet's position in this FIFO. Later gameplay
        // packets still use the same queue but do not postpone snapshot completion.
        if (type is ProtocolMessageType.SnapshotManifest or ProtocolMessageType.SnapshotChunk)
            _packetsThroughLastSnapshot = _packets.Count;
    }

    public bool TryPeek([NotNullWhen(true)] out byte[]? packet) => _packets.TryPeek(out packet);

    public void MarkSent()
    {
        QueuedBytes -= _packets.Dequeue().Length;
        if (_packetsThroughLastSnapshot != 0) _packetsThroughLastSnapshot--;
    }
}
