using System.Diagnostics;
using System.Linq;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Mod.Networking;

namespace OutlandersMultiplayer.Mod;

internal readonly record struct RemoteCursor(CursorPresence Position, long ReceivedAt, CursorPresence ClickPoint, long ClickedAt);

public sealed partial class MultiplayerController
{
    private RemoteCursor? _remoteCursor;
    private uint _remoteCursorSequence;

    internal bool HasCursorPeer =>
        _worldSession && _worldFailure == null && _relayTransport is SteamRelayTransport { IsRunning: true }
        && (_isHost ? _readyPeers.Count == 1 : CanSyncWorld);

    internal RemoteCursor? CurrentRemoteCursor => HasCursorPeer ? _remoteCursor : null;

    internal void SendLocalCursor(CursorPresence cursor)
    {
        if (!HasCursorPeer || !cursor.IsValid) return;

        var envelope = new ProtocolEnvelope(ProtocolMessageType.CursorPresence, NextSequence(), cursor.ToPayload());
        ((SteamRelayTransport)_relayTransport!).SendCursor(envelope, _isHost ? _readyPeers.First() : null);
    }

    private void ReceiveRemoteCursor(ProtocolEnvelope envelope)
    {
        if (!HasCursorPeer
            || (_remoteCursor.HasValue && unchecked((int)(envelope.Sequence - _remoteCursorSequence)) <= 0)
            || !CursorPresence.TryFromPayload(envelope.Payload, out var cursor))
        {
            return;
        }

        var receivedAt = Stopwatch.GetTimestamp();
        var clickedAt = _remoteCursor?.ClickedAt ?? 0;
        var clickPoint = _remoteCursor?.ClickPoint ?? default;
        if (cursor.Visible && _remoteCursor is { } previous && cursor.Click != previous.Position.Click)
        {
            clickedAt = receivedAt;
            clickPoint = cursor;
        }
        if (!cursor.Visible) clickedAt = 0;

        _remoteCursor = new RemoteCursor(cursor, receivedAt, clickPoint, clickedAt);
        _remoteCursorSequence = envelope.Sequence;
    }

    private void ResetCursorPresence()
    {
        _remoteCursor = null;
        _remoteCursorSequence = 0;
    }
}
