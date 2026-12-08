using System.Linq;

namespace OutlandersMultiplayer.Mod;

public sealed partial class MultiplayerController
{
    internal void ReportWorkerChangeFailure(uint playerId, string reason)
    {
        if (!_isHost) return;
        if (playerId == _localPlayerId)
            _state.SetNotice(reason);
        else if (_worldSession && _worldPlayerNames.ContainsKey(playerId) &&
                 _readyPeers.FirstOrDefault() is { } connectionId)
            SendRelayRejection(connectionId, reason);
    }
}
