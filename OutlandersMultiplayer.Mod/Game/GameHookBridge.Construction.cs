using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge
{
    private const string Occupied = "That location is occupied in the host world.";
    private const string OutsideWorld = "That location is outside the host world.";
    private const string FootprintOutsideWorld = "The building extends beyond the host world.";
    private const int ConstructionWorkPerFrame = 64;
    private static readonly long ConstructionWorkBudget = Stopwatch.Frequency / 500;
    private readonly Dictionary<BuildingAddress, SharedConstruction> _sharedBuildings = new();
    private readonly Dictionary<BuildingAddress, SharedConstruction> _unpublishedBuildings = new();
    private readonly Dictionary<BuildingAddress, SharedConstruction> _removedBuildings = new();
    private readonly Dictionary<BuildingAddress, ulong> _placementVersions = new();
    private readonly Dictionary<BuildingAddress, long> _missingHostConstruction = new();
    private readonly Queue<BuildingAddress> _inspectionOrder = new();
    private readonly HashSet<BuildingAddress> _inspections = new();
    private readonly LinkedList<BuildingAddress> _repairOrder = new();
    private readonly LinkedList<BuildingAddress> _liveWorkerRepairOrder = new();
    private readonly Dictionary<BuildingAddress, LinkedListNode<BuildingAddress>> _repairs = new();
    private readonly Dictionary<(int Category, int Key), (int X, int Y)> _seedPrefabDimensions = new();
    private ConstructionBindings? _construction;
    private int? _constructionWorld;
    private bool _constructionSession;
    private int _constructionSessionGeneration;
    private object[]? _constructionSeedEntities;
    private int _constructionSeedOffset;
    private ConstructionSeedStage _constructionSeedStage;
    private bool _sendFullConstruction;
    private string? _constructionRecipient;
    private Queue<BuildingAddress>? _fullConstructionOrder;
    private long _nextConstructionPublish;
    private long _nextConstructionUpdate;
    private int _inspectionsRemaining;
    private int _repairsRemaining;
    private int _repairTurn;
    private long _nextLiveWorkerRepair;
    private long _nextFullConstruction;
    private long _nextRepairRefresh;
    [ThreadStatic]
    private static int _refreshingSitePanel;

    private enum ConstructionSeedStage { Sites, Buildings, Finished }

    private void TryInstallConstructionHooks(Assembly game)
    {
        try
        {
            _construction = new ConstructionBindings(game);
            _harmony.Patch(_construction.RefreshSitePanel,
                prefix: new HarmonyLib.HarmonyMethod(typeof(GameHookBridge).GetMethod(nameof(BeginSitePanelRefresh), OutlandersGameApi.Static)!),
                finalizer: new HarmonyLib.HarmonyMethod(typeof(GameHookBridge).GetMethod(nameof(EndSitePanelRefresh), OutlandersGameApi.Static)!));
            PatchPrefix(_construction.TogglePriority, nameof(PriorityPrefix));
            PatchPrefix(_construction.RunCompletionJob, nameof(NativeCompletionPrefix));
        }
        catch (Exception error)
        {
            _log("Could not install shared construction hooks. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private static void BeginSitePanelRefresh() => _refreshingSitePanel++;

    private static void EndSitePanelRefresh() => _refreshingSitePanel--;

    private static bool PriorityPrefix(object __instance, bool __0) => _active?.CapturePriority(__instance, __0) ?? true;

    // The normal game update calls this job directly. Host-confirmed
    // completion on the guest runs the native job body through TryFinish.
    private static bool NativeCompletionPrefix() => _active?._controller.UsesHostConstruction != true;

    private bool CapturePriority(object panel, bool prioritized)
    {
        if (_construction == null || !_controller.IsSharedWorld) return true;
        if (_refreshingSitePanel > 0 || _applyingAcceptedCommand > 0) return false;
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;
        try
        {
            ResetConstructionStateIfNeeded();
            foreach (var selected in _construction.SelectedSites(panel).Distinct()
                         .Where(address => !_construction.HasPriority(address, prioritized))
                         .Select(address => new SitePriorityTarget(address, PlacementVersion(address),
                             _sharedBuildings.GetValueOrDefault(address)?.PriorityRevision ?? 0)).Chunk(64))
                SendGameIntent(SitePriorityIntent.CommandType, JsonSerializer.Serialize(new SitePriorityIntent(selected, prioritized)));
        }
        catch (Exception error)
        {
            _controller.State.SetNotice("Could not share the construction priority. " + OutlandersGameApi.ErrorMessage(error));
        }
        return false;
    }

    private static SitePriorityIntent ReadPriority(CommandEnvelope command)
    {
        var intent = JsonSerializer.Deserialize<SitePriorityIntent>(command.JsonPayload);
        if (intent?.Buildings == null || intent.Buildings.Length is < 1 or > 64 ||
            intent.Buildings.Any(target => !target.Address.IsValid) ||
            intent.Buildings.Select(target => target.Address).Distinct().Count() != intent.Buildings.Length)
            throw new InvalidDataException("Invalid selection for construction priority.");
        return intent;
    }

    private string? ValidatePriorityIntent(CommandEnvelope command)
    {
        if (_construction == null) return "Shared construction priority is unavailable.";
        ReadPriority(command);
        return null;
    }

    private string? ApplyPriorityIntent(CommandEnvelope command)
    {
        var intent = ReadPriority(command);
        ResetConstructionStateIfNeeded();
        try
        {
            var targets = intent.Buildings.Where(target => PlacementVersion(target.Address) == target.PlacementId &&
                !_removedBuildings.ContainsKey(target.Address) && _construction!.Read(target.Address) is { Complete: false })
                .ToArray();
            var stale = false;
            if (_controller.IsHost)
            {
                var current = targets.Where(target =>
                {
                    var state = _sharedBuildings.GetValueOrDefault(target.Address);
                    return target.PriorityRevision == (state?.PriorityRevision ?? 0);
                }).ToArray();
                stale = current.Length != targets.Length;
                targets = current;
                if (stale) RequestFullConstructionUpdate();
            }
            if (_controller.IsHost && targets.Length == 0)
                return stale
                    ? "The site priority already changed. Check its current priority and try again."
                    : "Those sites have finished or changed. Select them again to set their priority.";
            var sites = targets.Select(target => target.Address).ToArray();
            if (_controller.IsHost)
            {
                var applied = SetSharedPriority(sites, intent.Prioritized);
                if (applied.Count == 0) return "Outlanders could not apply priority to the selected sites.";
                var confirmed = targets.Where(target => applied.Contains(target.Address)).ToArray();
                foreach (var target in confirmed)
                {
                    var state = _sharedBuildings.GetValueOrDefault(target.Address) ??
                        new SharedConstruction(target.Address, null, null, false, null, null, false, target.PlacementId);
                    SetSharedConstruction(state with { Prioritized = intent.Prioritized, PriorityRevision = command.CommandId });
                }
                if (confirmed.Length != intent.Buildings.Length)
                    command.JsonPayload = JsonSerializer.Serialize(intent with { Buildings = confirmed });
            }
            else
            {
                // Store the accepted priority before touching the native site.
                // The repair queue can finish it even if the site is not ready.
                var ready = new HashSet<BuildingAddress>(sites);
                var immediate = new List<BuildingAddress>();
                foreach (var target in intent.Buildings)
                {
                    var address = target.Address;
                    if (IsStalePlacement(address, target.PlacementId)) continue;
                    var old = _sharedBuildings.GetValueOrDefault(address);
                    if (old?.PlacementId != target.PlacementId) old = null;
                    if (old?.PriorityRevision >= command.CommandId) continue;
                    _sharedBuildings[address] = (old ??
                        new SharedConstruction(address, null, null, false, null, null, false, target.PlacementId)) with
                    {
                        Prioritized = intent.Prioritized,
                        PriorityRevision = command.CommandId
                    };
                    QueueConstructionRepair(address);
                    if (ready.Contains(address)) immediate.Add(address);
                }
                if (immediate.Count > 0) SetSharedPriority(immediate.ToArray(), intent.Prioritized);
            }
        }
        catch (Exception error) when (!_controller.IsHost)
        {
            // The host also sends priority as construction state. Its repair
            // queue can retry once the guest's site and selection are ready.
            _log("Construction priority is catching up. " + OutlandersGameApi.ErrorMessage(error));
        }
        return null;
    }

    private HashSet<BuildingAddress> SetSharedPriority(IEnumerable<BuildingAddress> sites, bool prioritized)
    {
        var applied = new HashSet<BuildingAddress>();
        var changed = false;
        _applyingAcceptedCommand++;
        try
        {
            foreach (var address in sites)
            {
                try { changed |= _construction!.SetPriority(address, prioritized); }
                catch (Exception error)
                {
                    // Native code can throw after one of the components changes.
                    changed = true;
                    _log("Could not set construction priority. " + OutlandersGameApi.ErrorMessage(error));
                }
                try
                {
                    if (_construction!.HasPriority(address, prioritized)) applied.Add(address);
                }
                catch (Exception error)
                {
                    _log("Could not verify construction priority. " + OutlandersGameApi.ErrorMessage(error));
                }
            }
            if (changed)
            {
                try { _construction!.NotifyPriorityChanged(); }
                catch (Exception error)
                {
                    _log("Could not refresh the construction priority display. " + OutlandersGameApi.ErrorMessage(error));
                }
            }
        }
        finally { _applyingAcceptedCommand--; }
        return applied;
    }

    private string? ValidateBuildBatch(CommandEnvelope command)
    {
        var requested = BuildPlacementBatchIntent.FromJson(command.JsonPayload).Placements;
        if (_publishingNativePlacement > 0 && command.PlayerId == 1) return null;
        var blueprintError = PreparePlacementValidation(requested[0], requireDraggable: true, out var validation);
        if (blueprintError != null) return blueprintError;
        var allowed = new List<BuildPlacementIntent>(requested.Length);
        var footprints = new List<PlacementFootprint>(requested.Length);
        string? obstruction = null;
        foreach (var placement in requested)
        {
            if (_construction?.Read(BuildingAddress.From(placement)) != null) continue;
            var error = ValidatePlacementTiles(placement, validation, out var footprint);
            if (error is Occupied or PlacementRules.BlockedTerrain or OutsideWorld or FootprintOutsideWorld)
            {
                obstruction = error;
                continue;
            }
            if (error != null) return error;
            if (footprints.Any(placed => placed.Left < footprint.Right && placed.Right > footprint.Left &&
                    placed.Top < footprint.Bottom && placed.Bottom > footprint.Top))
                return "A building drag cannot contain overlapping footprints.";
            allowed.Add(placement);
            footprints.Add(footprint);
        }
        if (allowed.Count == 0) return obstruction ?? "These tiles already have that blueprint.";
        command.JsonPayload = new BuildPlacementBatchIntent { Placements = allowed.ToArray() }.ToJson();
        return null;
    }

    private void PlaceSharedSite(object instance, BuildPlacementIntent placement) =>
        _placeOneSite!.Invoke(instance, new[] { _placementCodec!.CreateSpawn(placement) });

    private void RecordPlacement(BuildPlacementIntent placement, uint playerId, ulong placementId)
    {
        if (_construction == null || !_controller.IsSharedWorld) return;
        ResetConstructionStateIfNeeded();
        var address = BuildingAddress.From(placement);
        if (IsStalePlacement(address, placementId)) return;
        _placementVersions[address] = placementId;
        _removedBuildings.Remove(address);
        if (!_controller.IsHost) return;
        var site = _construction.Read(address);
        SetSharedConstruction(new SharedConstruction(address, placement, _controller.BuilderName(playerId),
            site?.Complete, null, null, false, PlacementId: placementId));
    }

    private void TrackConstruction(BuildingAddress address)
    {
        ResetConstructionStateIfNeeded();
        if (_removedBuildings.ContainsKey(address)) return;
        _sharedBuildings.TryGetValue(address, out var old);
        if (_construction?.Read(address) is not { } site) return;
        SetSharedConstruction(new SharedConstruction(address, old?.Placement, old?.Builder,
            site.Complete, old?.Prioritized, _workerBindings?.ReadCapacity(site.Manager, site.Entity), false,
            PlacementId: PlacementVersion(address), PriorityRevision: old?.PriorityRevision ?? 0));
    }

    private void SetSharedConstruction(SharedConstruction building)
    {
        _sharedBuildings.TryGetValue(building.Address, out var old);
        QueueInspection(building.Address);
        if (old == building) return;
        _sharedBuildings[building.Address] = building;
        QueueConstructionDelta(building);
    }

    private void QueueConstructionDelta(SharedConstruction building)
    {
        if (_controller.ConstructionRecipient != null)
            _unpublishedBuildings[building.Address] = building;
    }

    private void RequestFullConstructionUpdate()
    {
        _sendFullConstruction = true;
        _nextClockSample = 0;
    }

    private void ResetConstructionStateIfNeeded()
    {
        var activeWorld = _controller.ActiveWorldIdentity;
        var activeSession = _controller.IsSharedWorld;
        var generation = _controller.WorldSessionGeneration;
        if (activeWorld == _constructionWorld && activeSession == _constructionSession &&
            generation == _constructionSessionGeneration) return;
        _constructionWorld = activeWorld;
        _constructionSession = activeSession;
        _constructionSessionGeneration = generation;
        _constructionSeedStage = ConstructionSeedStage.Sites;
        _constructionSeedEntities = null;
        _constructionSeedOffset = 0;
        _seedPrefabDimensions.Clear();
        _sharedBuildings.Clear();
        _unpublishedBuildings.Clear();
        _removedBuildings.Clear();
        _placementVersions.Clear();
        _missingHostConstruction.Clear();
        _guestRemovals.Clear();
        _inspectionOrder.Clear();
        _inspections.Clear();
        _repairOrder.Clear();
        _liveWorkerRepairOrder.Clear();
        _repairs.Clear();
        ResetWorkerState();
        _constructionRecipient = null;
        _fullConstructionOrder = null;
        _nextConstructionPublish = 0;
        _nextConstructionUpdate = 0;
        _inspectionsRemaining = 0;
        _repairsRemaining = 0;
        _repairTurn = 0;
        _nextLiveWorkerRepair = 0;
        _nextFullConstruction = 0;
        _nextRepairRefresh = 0;
    }

    private void UpdateSharedConstruction()
    {
        if (_construction == null) return;
        ResetConstructionStateIfNeeded();
        if (!_constructionSession || _constructionWorld == null) return;
        var now = Environment.TickCount64;
        try
        {
            if (_controller.IsHost)
            {
                SeedExistingConstruction();
                ApplyPendingWorkerChanges();
                InspectHostConstruction(now);
                PublishPendingConstruction(now);
            }
            else
            {
                RepairGuestConstruction();
            }
        }
        catch (Exception error)
        {
            if (now < _nextConstructionError) return;
            _nextConstructionError = now + 5000;
            _log("Shared construction update failed. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private long _nextConstructionError;

    private void SeedExistingConstruction()
    {
        if (_constructionSeedStage == ConstructionSeedStage.Finished || _construction!.BeginLookup() is not { } lookup)
            return;
        var buildings = _constructionSeedStage == ConstructionSeedStage.Buildings;
        try
        {
            var entities = _constructionSeedEntities ??= _construction.CaptureExistingEntities(lookup, buildings);
            var end = Math.Min(entities.Length, _constructionSeedOffset + ConstructionWorkPerFrame);
            var deadline = Stopwatch.GetTimestamp() + ConstructionWorkBudget;
            for (; _constructionSeedOffset < end && Stopwatch.GetTimestamp() < deadline; _constructionSeedOffset++)
            {
                var entity = entities[_constructionSeedOffset];
                if (_construction.ReadExistingEntity(lookup, entity, buildings) is not { } seed ||
                    _removedBuildings.ContainsKey(seed.Address)) continue;
                var prior = _sharedBuildings.GetValueOrDefault(seed.Address);
                if (prior is { Placement: not null } or { PlacementId: > 0 }) continue;
                SeedConstruction(lookup, entity, seed.Address, seed.Prioritized, buildings, prior);
            }
            if (_constructionSeedOffset < entities.Length) return;
        }
        catch (Exception error)
        {
            _log("Could not track construction that started before hosting. " + OutlandersGameApi.ErrorMessage(error));
        }
        _constructionSeedEntities = null;
        _constructionSeedOffset = 0;
        _constructionSeedStage = buildings ? ConstructionSeedStage.Finished : ConstructionSeedStage.Buildings;
        if (buildings) _seedPrefabDimensions.Clear();
    }

    private void SeedConstruction(ConstructionBindings.Lookup lookup, object entity, BuildingAddress address,
        bool? priority, bool complete, SharedConstruction? prior)
    {
        BuildPlacementIntent? placement = null;
        try
        {
            var candidate = new BuildPlacementIntent
            {
                Category = address.Category, Key = address.Key, PositionX = address.X, PositionY = address.Y,
                Rotation = _construction!.ReadRotation(lookup.Manager, entity), SizeX = 1, SizeY = 1
            };
            var key = (address.Category, address.Key);
            if (!_seedPrefabDimensions.TryGetValue(key, out var size))
            {
                var definition = _placementDefinition!.Invoke(lookup.World, new[] { _placementCodec!.CreatePrefabKey(candidate) });
                var dimensions = definition?.GetType().GetProperty("Dimensions", OutlandersGameApi.Instance)?.GetValue(definition);
                if (dimensions != null)
                {
                    var type = dimensions.GetType();
                    size = ((int)type.GetField("x")!.GetValue(dimensions)!, (int)type.GetField("y")!.GetValue(dimensions)!);
                    _seedPrefabDimensions.Add(key, size);
                }
            }
            candidate.SizeX = size.X;
            candidate.SizeY = size.Y;
            if (PlacementFootprint.TryCreate(candidate, out _)) placement = candidate;
        }
        catch (Exception error)
        {
            _log("Could not read an existing construction footprint. " + OutlandersGameApi.ErrorMessage(error));
        }
        SetSharedConstruction(new SharedConstruction(address, placement, prior?.Builder, complete, prior?.Prioritized ?? priority,
            complete ? _workerBindings?.ReadCapacity(lookup.Manager, entity) : null, false,
            PriorityRevision: prior?.PriorityRevision ?? 0));
    }

    private void InspectHostConstruction(long now)
    {
        if (_inspectionsRemaining == 0)
        {
            if (now < _nextConstructionUpdate || _inspectionOrder.Count == 0) return;
            _nextConstructionUpdate = now + (_controller.ConstructionRecipient == null ? 500 : 100);
            _inspectionsRemaining = Math.Min(_inspectionOrder.Count, 96);
        }
        if (_construction!.BeginLookup() is not { } lookup) return;
        var count = Math.Min(_inspectionsRemaining, ConstructionWorkPerFrame);
        var deadline = Stopwatch.GetTimestamp() + ConstructionWorkBudget;
        for (var i = 0; i < count && Stopwatch.GetTimestamp() < deadline; i++)
        {
            _inspectionsRemaining--;
            var address = _inspectionOrder.Dequeue();
            _inspections.Remove(address);
            if (!_sharedBuildings.TryGetValue(address, out var old)) continue;
            (object Entity, object Manager, bool Complete)? site;
            try { site = _construction.Read(lookup, address); }
            catch
            {
                QueueInspection(address);
                throw;
            }
            if (site == null)
            {
                if (old.Complete == null || !_missingHostConstruction.TryGetValue(address, out var firstMissing) ||
                    now - firstMissing < 1500)
                {
                    _missingHostConstruction.TryAdd(address, now);
                    QueueInspection(address);
                    continue;
                }
                var removed = new SharedConstruction(address, null, null, null, null, null, Removed: true, PlacementId: old.PlacementId);
                RememberRemoval(removed);
                QueueConstructionDelta(removed);
                continue;
            }
            _missingHostConstruction.Remove(address);
            QueueInspection(address);
            var capacity = site.Value.Complete ? _workerBindings?.ReadCapacity(site.Value.Manager, site.Value.Entity) : null;
            SetSharedConstruction(old with { Complete = site.Value.Complete, WorkerCapacity = capacity });
        }
    }

    private void PublishPendingConstruction(long now)
    {
        var recipient = _controller.ConstructionRecipient;
        if (_constructionRecipient != recipient)
        {
            _constructionRecipient = recipient;
            // A new guest loads a fresh snapshot. The previous guest's pending
            // deltas can predate that snapshot and must not be replayed on top of it.
            _unpublishedBuildings.Clear();
            _fullConstructionOrder = null;
            _sendFullConstruction = recipient != null;
        }
        if (recipient == null) return;
        if ((_sendFullConstruction || now >= _nextFullConstruction) && _fullConstructionOrder is not { Count: > 0 })
        {
            _sendFullConstruction = false;
            _nextFullConstruction = now + 10000;
            _fullConstructionOrder = new Queue<BuildingAddress>(_removedBuildings.Keys.Concat(
                _sharedBuildings.Keys.OrderByDescending(PlacementVersion)));
        }
        if (now < _nextConstructionPublish || !_controller.CanPublishConstruction(recipient)) return;
        const int count = MultiplayerController.ConstructionBatchSize;
        if (_unpublishedBuildings.Count > 0)
        {
            var changes = _unpublishedBuildings.Values.Take(count).ToArray();
            _controller.PublishConstruction(recipient, changes);
            foreach (var change in changes) _unpublishedBuildings.Remove(change.Address);
        }
        if (_fullConstructionOrder is not { Count: > 0 } full) return;
        _nextConstructionPublish = now + 50;
        var batch = new List<SharedConstruction>(count);
        while (batch.Count < count && full.TryDequeue(out var address))
        {
            if (_removedBuildings.TryGetValue(address, out var state) || _sharedBuildings.TryGetValue(address, out state))
                batch.Add(state);
        }
        _controller.PublishConstruction(recipient, batch);
    }

    private void ReceiveConstructionUpdate(SharedConstruction[] buildings)
    {
        ResetConstructionStateIfNeeded();
        foreach (var building in buildings)
        {
            var address = building.Address;
            if (PlacementVersion(address) > building.PlacementId) continue;
            if (building.Removed)
            {
                RememberRemoval(building);
                ScheduleGuestRemoval(building);
            }
            else
            {
                if (IsStalePlacement(address, building.PlacementId)) continue;
                _placementVersions[address] = building.PlacementId;
                _removedBuildings.Remove(address);
                var prior = _sharedBuildings.GetValueOrDefault(address);
                _sharedBuildings[address] = prior?.PlacementId == building.PlacementId &&
                    prior.PriorityRevision > building.PriorityRevision
                    ? building with { PriorityRevision = prior.PriorityRevision, Prioritized = prior.Prioritized }
                    : building;
                QueueConstructionRepair(address, prioritizeWorker: PrioritizeWorkerUpdate(prior, building));
            }
        }
    }

    private ulong PlacementVersion(BuildingAddress address) => _placementVersions.GetValueOrDefault(address);

    private bool IsStalePlacement(BuildingAddress address, ulong id) => PlacementVersion(address) > id ||
        (_removedBuildings.TryGetValue(address, out var removal) && removal.PlacementId >= id);

    private void RememberRemoval(SharedConstruction removal)
    {
        if (_removedBuildings.TryGetValue(removal.Address, out var existing) &&
            existing.PlacementId == removal.PlacementId && existing.Recycled) return;
        _placementVersions[removal.Address] = removal.PlacementId;
        _removedBuildings[removal.Address] = removal;
        _sharedBuildings.Remove(removal.Address);
        _missingHostConstruction.Remove(removal.Address);
        DiscardWorkerState(removal.Address);
    }

    private void QueueInspection(BuildingAddress address)
    {
        if (_inspections.Add(address)) _inspectionOrder.Enqueue(address);
    }

    private void QueueConstructionRepair(BuildingAddress address, bool prioritizeWorker = false)
    {
        if (_repairs.TryGetValue(address, out var node))
        {
            if (prioritizeWorker && node.List == _repairOrder)
            {
                _repairOrder.Remove(node);
                _liveWorkerRepairOrder.AddLast(node);
            }
            return;
        }
        var queue = prioritizeWorker ? _liveWorkerRepairOrder : _repairOrder;
        _repairs.Add(address, queue.AddLast(address));
    }

    private void RepairGuestConstruction()
    {
        var now = Environment.TickCount64;
        if (_repairsRemaining == 0)
        {
            if (now < _nextConstructionUpdate || _repairs.Count == 0) return;
            _nextConstructionUpdate = now + 150;
            _repairsRemaining = Math.Min(_repairs.Count, 32);
        }
        var normal = _repairOrder.Count;
        var liveWorkers = now >= _nextLiveWorkerRepair ? Math.Min(_liveWorkerRepairOrder.Count, 8) : 0;
        var deadline = Stopwatch.GetTimestamp() + ConstructionWorkBudget;
        var needsRefresh = false;
        while (_repairsRemaining > 0 && (normal > 0 || liveWorkers > 0) && Stopwatch.GetTimestamp() < deadline)
        {
            _repairsRemaining--;
            // Reserve every fourth repair for baseline verification when both queues have work.
            var live = liveWorkers > 0 && (normal == 0 || _repairTurn != 3);
            _repairTurn = (_repairTurn + 1) % 4;
            var queue = live ? _liveWorkerRepairOrder : _repairOrder;
            var node = queue.First!;
            queue.RemoveFirst();
            var address = node.Value;
            if (live)
            {
                liveWorkers--;
                _nextLiveWorkerRepair = now + 50;
            }
            else normal--;
            try
            {
                var converged = ReconcileGuestRemoval(address) &&
                    (!_sharedBuildings.TryGetValue(address, out var building) || RepairBuilding(building));
                if (converged)
                {
                    _repairs.Remove(address);
                    _controller.ReportConstructionRepaired(address);
                }
                else
                {
                    queue.AddLast(node);
                    needsRefresh = true;
                }
            }
            catch (Exception error)
            {
                queue.AddLast(node);
                needsRefresh = true;
                if (now < _nextConstructionError) continue;
                _nextConstructionError = now + 5000;
                _log("Shared construction is still catching up. " + OutlandersGameApi.ErrorMessage(error));
            }
        }
        if (needsRefresh && now >= _nextRepairRefresh && _controller.CanSyncWorld)
        {
            _nextRepairRefresh = now + 5000;
            _controller.RequestConstructionRepair();
        }
    }

    private bool RepairBuilding(SharedConstruction building)
    {
        var address = building.Address;
        var site = _construction!.Read(address);
        if (site == null && building.Placement is { } placement && CanReplayPlacement(placement))
        {
            var placementSystem = OutlandersGameApi.Singleton(_sitePlacementType!);
            if (placementSystem == null) return false;
            _applyingAcceptedCommand++;
            try { PlaceSharedSite(placementSystem, placement); }
            finally { _applyingAcceptedCommand--; }
            site = _construction.Read(address);
        }
        if (site == null) return false;
        if (building.Complete == true && !site.Value.Complete)
        {
            if (!_construction.TryFinish(address)) return false;
            site = _construction.Read(address);
            if (site is not { Complete: true }) return false;
        }
        if (building.Prioritized is { } priority && site is { Complete: false } &&
            !_construction.HasPriority(address, priority) &&
            !SetSharedPriority(new[] { address }, priority).Contains(address))
            return false;
        return building.WorkerCapacity is not { } capacity || ReconcileWorkerCapacity(address, capacity);
    }

    internal string? FindBuilder(float x, float y)
    {
        var address = _construction?.At(x, y);
        return address is { } target && _sharedBuildings.TryGetValue(target, out var entry) ? entry.Builder : null;
    }
}
