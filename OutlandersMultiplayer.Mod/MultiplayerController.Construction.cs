using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Mod.Game;
using OutlandersMultiplayer.Mod.Networking;

namespace OutlandersMultiplayer.Mod;

public sealed partial class MultiplayerController
{
    internal const int ConstructionBatchSize = 32;
    internal event Action? ConstructionUpdateRequested;
    internal event Action<SharedConstruction[]>? ConstructionUpdateReceived;

    internal string FriendName => !_isHost ? _hostName :
        _readyPeers.FirstOrDefault() is { } peer ? _relayPlayerNames[peer] : "Friend";

    internal string BuilderName(uint id) => id == 1 ? _hostName : _worldPlayerNames.GetValueOrDefault(id, "Guest");

    private void RequestConstructionUpdate() => ConstructionUpdateRequested?.Invoke();

    internal void RequestConstructionRepair()
    {
        if (CanSyncWorld) _retryConstructionRefresh = !RequestWorldUpdates();
    }

    internal string? ConstructionRecipient => HasClockRecipient ? _readyPeers.FirstOrDefault() : null;

    internal bool CanPublishConstruction(string recipient) =>
        _relayTransport is SteamRelayTransport steam && steam.HasConstructionQueueCapacity(recipient);

    internal void PublishConstruction(string recipient, IReadOnlyCollection<SharedConstruction> buildings)
    {
        if (buildings.Count == 0 || !_readyPeers.Contains(recipient)) return;
        var envelope = new ProtocolEnvelope(ProtocolMessageType.WorldConstruction, NextSequence(),
            JsonSerializer.SerializeToUtf8Bytes(buildings));
        _relayTransport?.SendToClient(recipient, envelope);
    }

    private void ReadConstructionUpdate(ProtocolEnvelope envelope)
    {
        if (!IsWorldGuest || envelope.Payload.Length > 24 * 1024) return;
        try
        {
            var buildings = JsonSerializer.Deserialize<SharedConstruction[]>(envelope.Payload);
            if (buildings == null || buildings.Length > ConstructionBatchSize) return;
            foreach (var building in buildings)
            {
                if (building == null || !building.Address.IsValid || building.Builder?.Length > 64 ||
                    building.Recycled && (!building.Removed || building.Address.Category != BuildPlacementIntent.BuildingPrefabCategory) ||
                    building.WorkerCapacity is < 0 or > 128) return;
                if (building.Placement is { } placement)
                {
                    placement.Validate();
                    if (BuildingAddress.From(placement) != building.Address) return;
                }
            }
            ConstructionUpdateReceived?.Invoke(buildings);
        }
        catch (Exception error) when (error is JsonException or System.IO.InvalidDataException)
        {
            _log("Ignored an invalid shared construction update.");
        }
    }
}
