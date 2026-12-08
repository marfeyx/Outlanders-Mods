using System;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

internal readonly record struct BuildingAddress(float X, float Y, int Category, int Key)
{
    internal static BuildingAddress From(BuildPlacementIntent placement) =>
        new(placement.PositionX, placement.PositionY, placement.Category, placement.Key);

    internal static BuildingAddress From(WorkerSlotIntent worker) =>
        new(worker.PositionX, worker.PositionY, worker.BuildingCategory, worker.BuildingKey);

    internal bool IsValid => float.IsFinite(X) && float.IsFinite(Y) && Math.Abs(X) <= 1_000_000 &&
        Math.Abs(Y) <= 1_000_000 && (Category == BuildPlacementIntent.BuildingPrefabCategory && Key > 0 ||
        Category == BuildPlacementIntent.PlantPrefabCategory && Key >= 0);
}

internal readonly record struct SitePriorityTarget(BuildingAddress Address, ulong PlacementId, ulong PriorityRevision = 0);

internal sealed record SitePriorityIntent(SitePriorityTarget[] Buildings, bool Prioritized)
{
    internal const string CommandType = "outlanders.build.priority";
}

internal sealed record RecycleIntent(BuildingAddress Address, ulong PlacementId)
{
    internal const string CommandType = "outlanders.build.recycle";
}

internal sealed record SharedConstruction(BuildingAddress Address, BuildPlacementIntent? Placement, string? Builder,
    bool? Complete, bool? Prioritized, int? WorkerCapacity, bool Removed,
    ulong PlacementId = 0, bool Recycled = false, ulong PriorityRevision = 0);
