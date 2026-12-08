using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Core.Session;
using OutlandersMultiplayer.Core.Snapshots;
using OutlandersMultiplayer.Mod.Game;
using OutlandersMultiplayer.Mod.Networking;

namespace OutlandersMultiplayer.Mod;

public sealed partial class MultiplayerController
{
    private const int MaxDeferredWorldMessages = 2048;
    private const int MaxDeferredWorldBytes = 4 * 1024 * 1024;
    private const int MaxPackagingBacklogBytes = 512 * 1024;
    private static readonly TimeSpan SnapshotConfirmationTimeout = WorldProgressTimeout + SandboxWorldBridge.LoadTimeout;
    private PendingHostSnapshot? _pendingHostSnapshot;
    private PendingGuestSnapshot? _pendingGuestSnapshot;
    private SnapshotManifest? _loadedGuestSnapshot;
    private long _guestReplayAfter;
    private int _guestSettleFrames;
    private SnapshotSendCursor? _steamSnapshotSend;
    private long _hostJoinDeadline;

    private void CheckPendingWorldJoin()
    {
        if (_joiningPeer is not { } connectionId || _hostSnapshot == null || _steamSnapshotSend != null ||
            _relayTransport is not SteamRelayTransport steam || steam.HasQueuedSnapshotPackets(connectionId))
        {
            _hostJoinDeadline = 0;
            return;
        }

        // Start the load deadline once the snapshot has moved into Steam's send buffer.
        // Larger snapshots can take much longer on a slower connection. Gameplay
        // frames queued behind the snapshot must not keep this deadline from starting.
        var now = Environment.TickCount64;
        if (_hostJoinDeadline == 0) _hostJoinDeadline = now + (long)SnapshotConfirmationTimeout.TotalMilliseconds;
        if (now < _hostJoinDeadline) return;

        steam.ExpireJoin(connectionId);
        WorldPeerDisconnected(connectionId);
        _log("The guest did not confirm the shared sandbox before the join expired.");
    }

    private void PumpSteamSnapshot()
    {
        if (_steamSnapshotSend is not { } sending || _relayTransport is not SteamRelayTransport steam ||
            steam.GetGuestQueuedBytes(sending.ConnectionId) is not int queuedBytes) return;

        sending.Pump(queuedBytes, chunk => steam.SendToClient(sending.ConnectionId,
            new ProtocolEnvelope(ProtocolMessageType.SnapshotChunk, NextSequence(), chunk.ToPayload())));
        if (!sending.IsComplete) return;

        _steamSnapshotSend = null;
        _log($"Queued snapshot {sending.Package.Manifest.SnapshotId} for the guest.");
    }

    private void StartSnapshotPackaging(string connectionId, byte[] saveBytes, Action<SnapshotPackage> onReady,
        Action<string> onError)
    {
        _pendingHostSnapshot = new PendingHostSnapshot(
            connectionId, new SnapshotWork<SnapshotPackage>(token =>
                SnapshotService.Create("Sandbox.dat", saveBytes, ProtocolConstants.SnapshotChunkSize, token)), onReady, onError);
    }

    private void CancelPendingHostSnapshot()
    {
        _pendingHostSnapshot?.Work.Cancel();
        _pendingHostSnapshot = null;
    }

    private bool BufferSnapshotCommand(string connectionId, ProtocolEnvelope envelope)
    {
        var pending = _pendingHostSnapshot;
        if (pending == null || pending.ConnectionId != connectionId) return false;
        if (pending.Commands.Count >= MaxDeferredWorldMessages ||
            envelope.Payload.Length > MaxPackagingBacklogBytes - pending.BufferedBytes)
        {
            CancelPendingHostSnapshot();
            pending.OnError("Too many changes arrived while packaging the sandbox.");
            FlushSnapshotCommands(pending);
            return false;
        }

        // These changes happened after capture. Deliver them after the snapshot, in order.
        pending.Commands.Enqueue(envelope);
        pending.BufferedBytes += envelope.Payload.Length;
        return true;
    }

    private void FlushSnapshotCommands(PendingHostSnapshot pending)
    {
        if (!_readyPeers.Contains(pending.ConnectionId) &&
            !(_joiningPeer == pending.ConnectionId && _hostSnapshot != null)) return;
        foreach (var command in pending.Commands) _relayTransport?.SendToClient(pending.ConnectionId, command);
    }

    private void StartSnapshotUnpacking(SnapshotPackage package)
    {
        _initialLoadScheduled = true;
        _state.SetStatus(SessionStatus.Joining, "Checking the shared sandbox…");
        ExtendProgressDeadline();
        _pendingGuestSnapshot = new PendingGuestSnapshot(
            package.Manifest, new SnapshotWork<byte[]>(token => SnapshotService.Reassemble(package.Manifest, package.Chunks, token)));
    }

    private void PollSnapshotWork()
    {
        if (_pendingHostSnapshot is { Work.IsCompleted: true } host)
        {
            _pendingHostSnapshot = null;
            var (package, error) = host.Work.GetResult();
            if (package == null)
            {
                host.OnError(error ?? "Could not package the sandbox.");
            }
            else
            {
                try { host.OnReady(package); }
                catch (Exception ex) { host.OnError(ex.Message); }
            }
            FlushSnapshotCommands(host);
        }

        if (_pendingGuestSnapshot is { Work.IsCompleted: true } guest)
        {
            _pendingGuestSnapshot = null;
            var (saveBytes, error) = guest.Work.GetResult();
            if (saveBytes == null) RejectSnapshotTransfer(error ?? "Could not unpack the sandbox.");
            else OpenGuestSnapshot(guest.Manifest, saveBytes);
        }
    }

    private void OpenGuestSnapshot(SnapshotManifest manifest, byte[] saveBytes)
    {
        _state.SetStatus(SessionStatus.Joining, "Opening your friend’s sandbox…");
        ExtendProgressDeadline(SnapshotConfirmationTimeout);
        var generation = WorldSessionGeneration;
        _world!.Load(saveBytes, () =>
        {
            if (generation != WorldSessionGeneration) return;
            if (_world.WorldIdentity is not int identity)
            {
                FailWorld("The shared sandbox did not finish loading.");
                return;
            }

            _sharedWorldIdentity = identity;
            _guestReady = true;
            _loadedGuestSnapshot = manifest;
            _guestReplayAfter = Environment.TickCount64 + 250;
            _guestSettleFrames = 4;
        }, error =>
        {
            if (generation == WorldSessionGeneration) FailWorld(error);
        });
    }

    private void CompleteGuestJoin()
    {
        if (_loadedGuestSnapshot is not { } manifest) return;
        // The Sandbox can report loaded before native ECS systems finish their
        // first updates. Let them initialize and replay one command per frame.
        if (_guestSettleFrames > 0)
        {
            _guestSettleFrames--;
            return;
        }
        if (Environment.TickCount64 < _guestReplayAfter) return;
        if (_deferredWorldMessages.TryDequeue(out var pending))
        {
            _deferredWorldBytes -= pending.Payload.Length;
            ApplyAcceptedCommand(pending);
            return;
        }

        _loadedGuestSnapshot = null;
        _initialLoadScheduled = false;
        _state.SetStatus(SessionStatus.Connected, "Playing in your friend’s world");
        if (_pendingConstructionRepairs.Count != 0) _state.SetNotice(ConstructionCatchUpNotice);
        SendSnapshotStateHash(new StateHashReport { SnapshotId = manifest.SnapshotId, SaveHash = manifest.Sha256 });
    }

    // Only managed data work runs off-thread. The game thread owns and consumes the result.
    private sealed class SnapshotWork<T> where T : class
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task<(T? Result, string? Error)> _task;

        public SnapshotWork(Func<CancellationToken, T> work)
        {
            var token = _cancellation.Token;
            _task = Task.Run<(T?, string?)>(() =>
            {
                try { return (work(token), null); }
                catch (Exception ex) { return (null, ex.Message); }
            });
        }

        public bool IsCompleted => _task.IsCompleted;

        public (T? Result, string? Error) GetResult()
        {
            _cancellation.Dispose();
            return _task.GetAwaiter().GetResult();
        }

        public void Cancel()
        {
            _cancellation.Cancel();
            _cancellation.Dispose();
        }
    }

    private sealed record PendingHostSnapshot(string ConnectionId, SnapshotWork<SnapshotPackage> Work,
        Action<SnapshotPackage> OnReady, Action<string> OnError)
    {
        public Queue<ProtocolEnvelope> Commands { get; } = new();
        public int BufferedBytes { get; set; }
    }

    private sealed record PendingGuestSnapshot(SnapshotManifest Manifest, SnapshotWork<byte[]> Work);
}
