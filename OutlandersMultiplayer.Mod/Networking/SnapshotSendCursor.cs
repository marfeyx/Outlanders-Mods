using System;
using OutlandersMultiplayer.Core.Snapshots;

namespace OutlandersMultiplayer.Mod.Networking;

internal sealed class SnapshotSendCursor
{
    internal const int ChunksPerPoll = 8;
    internal const int PauseAtQueuedBytes = 128 * 1024;
    private int _nextChunk;

    public SnapshotSendCursor(string connectionId, SnapshotPackage package)
    {
        ConnectionId = connectionId;
        Package = package;
    }

    public string ConnectionId { get; }
    public SnapshotPackage Package { get; }
    public bool IsComplete => _nextChunk == Package.Chunks.Count;

    public void Pump(int queuedBytes, Action<SnapshotChunk> send)
    {
        // Gameplay keeps using the ordered queue while a guest loads the map.
        // A small backlog must not prevent the snapshot itself from progressing.
        if (queuedBytes >= PauseAtQueuedBytes) return;

        var end = Math.Min(_nextChunk + ChunksPerPoll, Package.Chunks.Count);
        for (; _nextChunk < end; _nextChunk++) send(Package.Chunks[_nextChunk]);
    }
}
