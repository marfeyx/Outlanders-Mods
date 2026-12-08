using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge
{
    private const int MaxPendingWorkerChanges = 512;
    private const int WorkerChangesPerUpdate = 16;
    private WorkerBindings? _workerBindings;
    private readonly Dictionary<BuildingAddress, PendingWorkerChanges> _pendingWorkerChanges = new();
    private readonly Queue<PendingWorkerChanges> _workerUpdateOrder = new();
    private readonly Dictionary<BuildingAddress, NativeWorkerCommand> _guestWorkerCommands = new();
    private readonly Dictionary<BuildingAddress, ulong> _expectedWorkerUpdates = new();
    private int _pendingWorkerCount;
    private long _nextWorkerUpdate;

    private readonly record struct NativeWorkerCommand(object Manager, object Entity);
    private readonly record struct WorkerChange(uint PlayerId, WorkerSlotIntent Intent);
    private readonly record struct PendingNativeWorkerChange(
        WorkerChange Request, NativeWorkerCommand Command, int ExpectedCapacity);

    private sealed class PendingWorkerChanges(BuildingAddress address)
    {
        public BuildingAddress Address { get; } = address;
        public Queue<WorkerChange> Changes { get; } = new();
        public PendingNativeWorkerChange? InFlight { get; set; }
    }

    private void TryInstallWorkerHooks(Assembly gameAssembly)
    {
        try
        {
            var worker = new WorkerBindings(gameAssembly);
            PatchPrefix(worker.AddButtonTap, nameof(AddWorkerButtonPrefix));
            PatchPrefix(worker.WorkerButtonRemove, nameof(WorkerButtonRemovePrefix));
            PatchPrefix(worker.PanelRemove, nameof(WorkplacePanelRemovePrefix));
            _workerBindings = worker;
        }
        catch (Exception ex)
        {
            _log("Worker slots could not be synchronized: " + OutlandersGameApi.ErrorMessage(ex));
        }
    }

    private static bool AddWorkerButtonPrefix(object __instance) =>
        _active?.CaptureWorkerChange(__instance, 1) ?? true;

    private static bool WorkerButtonRemovePrefix(object __instance) =>
        _active?.CaptureWorkerChange(__instance, -1) ?? true;

    private static bool WorkplacePanelRemovePrefix(object __instance) =>
        _active?.CaptureWorkerChange(__instance, -1, fromPanel: true) ?? true;

    private bool CaptureWorkerChange(object control, int delta, bool fromPanel = false)
    {
        if (_workerBindings == null || !_controller.IsSharedWorld || _applyingAcceptedCommand > 0) return true;
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;

        try
        {
            var intent = _workerBindings.Capture(control, delta, fromPanel);
            if (intent != null)
            {
                ResetConstructionStateIfNeeded();
                intent.PlacementId = PlacementVersion(BuildingAddress.From(intent));
                if (!SendGameIntent(WorkerSlotIntent.CommandType, intent.ToJson()) && !_controller.IsHost)
                    _controller.State.SetNotice("Could not send the worker change to the host.");
            }
        }
        catch (Exception ex)
        {
            _controller.State.SetNotice("Could not share the worker change. " + OutlandersGameApi.ErrorMessage(ex));
        }

        return false;
    }

    private string? ValidateWorkerIntent(CommandEnvelope command)
    {
        if (_workerBindings == null) return "Worker slot sharing is unavailable in this game build.";
        WorkerSlotIntent.FromJson(command.JsonPayload);
        return null;
    }

    private string? ApplyWorkerIntent(CommandEnvelope command)
    {
        if (_workerBindings == null) return "Worker slot sharing is unavailable in this game build.";
        ResetConstructionStateIfNeeded();
        var intent = WorkerSlotIntent.FromJson(command.JsonPayload);
        var address = BuildingAddress.From(intent);
        if (!_controller.IsHost)
        {
            if (!IsStalePlacement(address, intent.PlacementId)) _expectedWorkerUpdates[address] = intent.PlacementId;
            return null;
        }
        if (!MatchesWorkplace(address, intent.PlacementId))
        {
            if (command.PlayerId != 1) RequestFullConstructionUpdate();
            return "This workplace changed or is still catching up. Try again after the next host update.";
        }
        if (_construction?.Read(address) is not { } site)
            return "That workplace is no longer on the map.";
        if (!site.Complete) return "Finish building this workplace before changing its worker slots.";
        if (!_workerBindings.HasWorkerSlots(site.Manager, site.Entity)) return "That building has no worker slots.";
        if (_pendingWorkerCount >= MaxPendingWorkerChanges) return "The host is still applying worker changes.";
        if (!_pendingWorkerChanges.TryGetValue(address, out var pending))
        {
            pending = new PendingWorkerChanges(address);
            _pendingWorkerChanges.Add(address, pending);
            _workerUpdateOrder.Enqueue(pending);
        }
        pending.Changes.Enqueue(new WorkerChange(command.PlayerId, intent));
        _pendingWorkerCount++;
        return null;
    }

    private void ApplyPendingWorkerChanges()
    {
        if (_workerUpdateOrder.Count == 0) return;
        var now = Environment.TickCount64;
        if (now < _nextWorkerUpdate) return;
        _nextWorkerUpdate = now + 50;
        var count = Math.Min(_workerUpdateOrder.Count, WorkerChangesPerUpdate);
        for (var i = 0; i < count; i++)
        {
            var pending = _workerUpdateOrder.Dequeue();
            var address = pending.Address;
            if (!ReferenceEquals(_pendingWorkerChanges.GetValueOrDefault(address), pending)) continue;
            try
            {
                if (pending.InFlight is { } submitted)
                {
                    if (_workerBindings!.IsPending(submitted.Command)) continue;
                    pending.InFlight = null;
                    _pendingWorkerCount--;
                    try
                    {
                        var actual = _construction!.Read(address) is { } updated
                            ? _workerBindings.ReadCapacity(updated.Manager, updated.Entity) : null;
                        if (actual != submitted.ExpectedCapacity)
                            _controller.ReportWorkerChangeFailure(submitted.Request.PlayerId,
                                "Outlanders did not apply the worker slot change. Check the current slots and try again.");
                        TrackConstruction(address);
                    }
                    catch (Exception ex)
                    {
                        _controller.ReportWorkerChangeFailure(submitted.Request.PlayerId,
                            "Could not verify the worker change. " + OutlandersGameApi.ErrorMessage(ex));
                    }
                }
                if (!pending.Changes.TryPeek(out var request)) continue;
                if (!MatchesWorkplace(address, request.Intent.PlacementId))
                {
                    pending.Changes.Dequeue();
                    _pendingWorkerCount--;
                    _controller.ReportWorkerChangeFailure(request.PlayerId,
                        "A queued worker change was skipped because the workplace changed.");
                    continue;
                }

                if (_construction!.Read(address) is not { Complete: true })
                {
                    DiscardWorkerState(address);
                    continue;
                }
                pending.Changes.Dequeue();
                try
                {
                    var native = _workerBindings!.Apply(request.Intent, out var expected);
                    if (native is { } command)
                        pending.InFlight = new PendingNativeWorkerChange(request, command, expected);
                    else
                        TrackConstruction(address);
                }
                catch (Exception ex)
                {
                    _controller.ReportWorkerChangeFailure(request.PlayerId,
                        "Could not apply the worker change. " + OutlandersGameApi.ErrorMessage(ex));
                }
                if (pending.InFlight == null) _pendingWorkerCount--;
            }
            finally
            {
                if (ReferenceEquals(_pendingWorkerChanges.GetValueOrDefault(address), pending))
                {
                    if (pending.Changes.Count != 0 || pending.InFlight != null) _workerUpdateOrder.Enqueue(pending);
                    else _pendingWorkerChanges.Remove(address);
                }
            }
        }
    }

    private bool MatchesWorkplace(BuildingAddress address, ulong placementId) =>
        PlacementVersion(address) == placementId && !IsStalePlacement(address, placementId);

    private bool PrioritizeWorkerUpdate(SharedConstruction? prior, SharedConstruction update)
    {
        if (update.WorkerCapacity == null) return false;
        if (_expectedWorkerUpdates.TryGetValue(update.Address, out var expectedId) && update.PlacementId >= expectedId)
        {
            _expectedWorkerUpdates.Remove(update.Address);
            if (update.PlacementId == expectedId) return true;
        }
        return prior?.PlacementId == update.PlacementId && prior.WorkerCapacity != update.WorkerCapacity;
    }

    private bool ReconcileWorkerCapacity(BuildingAddress address, int expected)
    {
        if (_workerBindings == null) return true;
        if (_guestWorkerCommands.TryGetValue(address, out var command))
        {
            if (_workerBindings.IsPending(command)) return false;
            _guestWorkerCommands.Remove(address);
        }
        var reconciled = _workerBindings.ReconcileCapacity(address, expected, out var submitted);
        if (submitted is { } nativeCommand) _guestWorkerCommands.Add(address, nativeCommand);
        return reconciled;
    }

    private void DiscardWorkerState(BuildingAddress address)
    {
        _guestWorkerCommands.Remove(address);
        _expectedWorkerUpdates.Remove(address);
        if (!_pendingWorkerChanges.Remove(address, out var pending)) return;
        _pendingWorkerCount -= pending.Changes.Count + (pending.InFlight.HasValue ? 1 : 0);
        var requesters = pending.Changes.Select(change => change.PlayerId).ToHashSet();
        if (pending.InFlight is { } submitted) requesters.Add(submitted.Request.PlayerId);
        foreach (var playerId in requesters)
            _controller.ReportWorkerChangeFailure(playerId,
                "A queued worker change could not apply because the workplace is no longer available.");
    }

    private void ResetWorkerState()
    {
        _pendingWorkerChanges.Clear();
        _workerUpdateOrder.Clear();
        _guestWorkerCommands.Clear();
        _expectedWorkerUpdates.Clear();
        _pendingWorkerCount = 0;
        _nextWorkerUpdate = 0;
    }

    private sealed class WorkerBindings
    {
        private static readonly BindingFlags Instance = OutlandersGameApi.Instance;
        private static readonly BindingFlags Static = OutlandersGameApi.Static;
        public MethodInfo AddButtonTap { get; }
        public MethodInfo WorkerButtonRemove { get; }
        public MethodInfo PanelRemove { get; }

        private readonly Type _worldType;
        private readonly Type _positionType;
        private readonly Type _addCommandType;
        private readonly Type _removeCommandType;
        private readonly PropertyInfo _worldManager;
        private readonly PropertyInfo _worldBounds;
        private readonly PropertyInfo _addButtonEntity;
        private readonly PropertyInfo _removeButtonWorkplace;
        private readonly PropertyInfo _removeButtonWorker;
        private readonly MethodInfo _lastEnabledSlot;
        private readonly MethodInfo _getWorkerButton;
        private readonly MethodInfo _getConstruction;
        private readonly MethodInfo _withinBounds;
        private readonly MethodInfo _gridPosition;
        private readonly MethodInfo _workplace;
        private readonly MethodInfo _hasWorkplace;
        private readonly MethodInfo _hasName;
        private readonly MethodInfo _hasAge;
        private readonly MethodInfo _worker;
        private readonly MethodInfo _name;
        private readonly MethodInfo _age;
        private readonly MethodInfo _newEntity;
        private readonly MethodInfo _entityExists;
        private readonly MethodInfo _destroyEntity;
        private readonly MethodInfo _addSlot;
        private readonly MethodInfo _removeSlot;
        private readonly MethodInfo _tagCommand;
        private NativeEntityQuery? _allWorkers;
        private NativeEntityQuery? _identifiedWorkers;
        private readonly object _nullEntity;

        public WorkerBindings(Assembly game)
        {
            _worldType = OutlandersGameApi.RequireType(game, "WorldBehaviour");
            _worldManager = OutlandersGameApi.RequireProperty(_worldType, "EntityManager", Instance);
            _worldBounds = OutlandersGameApi.RequireProperty(_worldType, "worldBounds", Instance);
            var manager = _worldManager.PropertyType;
            var ecs = manager.Assembly;
            var entity = ecs.GetType("Unity.Entities.Entity", throwOnError: true)!;
            _nullEntity = OutlandersGameApi.RequireProperty(entity, "Null", Static).GetValue(null)!;

            var add = OutlandersGameApi.RequireType(game, "AddWorkerButton");
            var remove = OutlandersGameApi.RequireType(game, "WorkerButton");
            var panel = OutlandersGameApi.RequireType(game, "WorkplacePanel");
            AddButtonTap = OutlandersGameApi.RequireMethod(add, "Tap", Instance);
            WorkerButtonRemove = OutlandersGameApi.RequireMethod(remove, "Remove", Instance);
            PanelRemove = OutlandersGameApi.RequireMethod(panel, "RemoveWorker", Instance);
            _addButtonEntity = OutlandersGameApi.RequireProperty(add, "entity", Instance);
            _removeButtonWorkplace = OutlandersGameApi.RequireProperty(remove, "workplaceEntity", Instance);
            _removeButtonWorker = OutlandersGameApi.RequireProperty(remove, "WorkerEntity", Instance);
            _lastEnabledSlot = OutlandersGameApi.RequireMethod(panel, "LastEnabledSlot", Instance);
            _getWorkerButton = OutlandersGameApi.RequireMethod(panel, "GetWorkerButton", Instance, typeof(int));

            var maps = OutlandersGameApi.RequireType(game, "Maps");
            _getConstruction = maps.GetMethods(Static).Single(method => method.Name == "GetConstruction" && method.GetParameters().Length == 1);
            _positionType = _getConstruction.GetParameters()[0].ParameterType;
            _withinBounds = OutlandersGameApi.RequireMethod(_worldBounds.PropertyType, "WithinBounds", Instance, _positionType);
            var worker = OutlandersGameApi.RequireType(game, "Worker");
            var name = OutlandersGameApi.RequireType(game, "Name");
            var age = OutlandersGameApi.RequireType(game, "Age");
            var workplace = OutlandersGameApi.RequireType(game, "Workplace");
            var getComponent = FindGenericEntityMethod(manager, "GetComponentData", entity, 1);
            _gridPosition = getComponent.MakeGenericMethod(OutlandersGameApi.RequireType(game, "GridPosition"));
            _workplace = getComponent.MakeGenericMethod(workplace);
            var hasComponent = FindGenericEntityMethod(manager, "HasComponent", entity, 1);
            _hasWorkplace = hasComponent.MakeGenericMethod(workplace);
            _hasName = hasComponent.MakeGenericMethod(name);
            _hasAge = hasComponent.MakeGenericMethod(age);
            _worker = getComponent.MakeGenericMethod(worker);
            _name = getComponent.MakeGenericMethod(name);
            _age = getComponent.MakeGenericMethod(age);

            _addCommandType = OutlandersGameApi.RequireType(game, "CMDAddWorkerSpace");
            _removeCommandType = OutlandersGameApi.RequireType(game, "CMDRemoveWorkerSpace");
            var addData = FindGenericEntityMethod(manager, "AddComponentData", entity, 2);
            _addSlot = addData.MakeGenericMethod(_addCommandType);
            _removeSlot = addData.MakeGenericMethod(_removeCommandType);
            _tagCommand = FindGenericEntityMethod(manager, "AddComponent", entity, 1)
                .MakeGenericMethod(OutlandersGameApi.RequireType(game, "Command"));
            _newEntity = OutlandersGameApi.RequireMethod(manager, "CreateEntity", Instance);
            _entityExists = OutlandersGameApi.RequireMethod(manager, "Exists", Instance, entity);
            _destroyEntity = OutlandersGameApi.RequireMethod(manager, "DestroyEntity", Instance, entity);
        }

        public WorkerSlotIntent? Capture(object control, int delta, bool fromPanel)
        {
            if (fromPanel)
            {
                var slot = (int)_lastEnabledSlot.Invoke(control, null)!;
                if (slot < 0) return null;
                var button = _getWorkerButton.Invoke(control, new object[] { slot });
                if (button == null) return null;
                control = button;
            }

            var manager = _worldManager.GetValue(CurrentWorld())!;
            var entity = (delta == 1 ? _addButtonEntity : _removeButtonWorkplace).GetValue(control)!;
            var position = Field(_gridPosition.Invoke(manager, new[] { entity })!, "Value");
            var construction = _getConstruction.Invoke(null, new[] { position })!;
            if (!SameEntity(Field(construction, "Entity"), entity))
                throw new InvalidOperationException("The selected workplace is no longer on the map.");
            var key = Field(construction, "Key");

            var intent = new WorkerSlotIntent
            {
                PositionX = (float)Field(position, "x"),
                PositionY = (float)Field(position, "y"),
                BuildingCategory = NormalizeBuildingCategory(key),
                BuildingKey = (int)Field(key, "Key"),
                Delta = delta
            };
            if (delta == -1 && _removeButtonWorker.GetValue(control) is { } worker && !SameEntity(worker, _nullEntity))
            {
                var target = new[] { worker };
                if (_entityExists.Invoke(manager, target) is true &&
                    _hasName.Invoke(manager, target) is true && _hasAge.Invoke(manager, target) is true)
                    intent.Worker = ReadWorkerIdentity(manager, worker);
            }
            return intent;
        }

        public bool HasWorkerSlots(object manager, object entity) =>
            _hasWorkplace.Invoke(manager, new[] { entity }) is true;

        public int? ReadCapacity(object manager, object entity)
        {
            var target = new[] { entity };
            return _hasWorkplace.Invoke(manager, target) is true
                ? (int)Field(_workplace.Invoke(manager, target)!, "CurrentCapacity") : null;
        }

        public bool IsPending(NativeWorkerCommand command) =>
            _entityExists.Invoke(command.Manager, new[] { command.Entity }) is true;

        public bool ReconcileCapacity(BuildingAddress address, int expected, out NativeWorkerCommand? command)
        {
            command = null;
            if (ResolveWorkplace(address) is not { } workplace) return false;
            var data = _workplace.Invoke(workplace.Manager, new[] { workplace.Entity })!;
            var current = (int)Field(data, "CurrentCapacity");
            var target = Math.Min(expected, (int)Field(data, "MaxCapacity"));
            if (current == target) return true;
            var releaseWorker = current > target && (int)Field(data, "Occupants") >= current;
            var worker = releaseWorker
                ? ResolveWorker(workplace.Manager, workplace.Entity, null) : _nullEntity;
            if (releaseWorker && SameEntity(worker, _nullEntity)) return false;
            command = Enqueue(workplace.Manager, workplace.Entity, worker, adding: current < target);
            return false;
        }

        public NativeWorkerCommand? Apply(WorkerSlotIntent intent, out int expectedCapacity)
        {
            var target = ResolveWorkplace(BuildingAddress.From(intent))
                ?? throw new InvalidOperationException("The workplace is no longer available.");
            var capacity = _workplace.Invoke(target.Manager, new[] { target.Entity })!;
            var current = (int)Field(capacity, "CurrentCapacity");
            var adding = intent.Delta == 1;
            expectedCapacity = current;
            if (adding ? current >= (int)Field(capacity, "MaxCapacity") : current <= 0)
                return null;
            var worker = _nullEntity;
            if (!adding)
            {
                if (intent.Worker != null)
                    worker = ResolveWorker(target.Manager, target.Entity, intent.Worker);
                // Either player can submit a slot change after a villager moved.
                // Prefer the selected villager, then release a vacant slot or
                // an assigned villager when every slot is occupied.
                if (SameEntity(worker, _nullEntity) && (int)Field(capacity, "Occupants") >= current)
                {
                    worker = ResolveWorker(target.Manager, target.Entity, null);
                    if (SameEntity(worker, _nullEntity))
                        throw new InvalidOperationException("Outlanders could not resolve a worker in the occupied slots.");
                }
            }
            expectedCapacity += intent.Delta;
            return Enqueue(target.Manager, target.Entity, worker, adding);
        }

        private (object Entity, object Manager)? ResolveWorkplace(BuildingAddress address)
        {
            var world = CurrentWorld();
            var manager = _worldManager.GetValue(world)!;
            var position = Activator.CreateInstance(_positionType, new object[] { address.X, address.Y })!;
            if (_withinBounds.Invoke(_worldBounds.GetValue(world), new[] { position }) is not true)
                return null;

            var construction = _getConstruction.Invoke(null, new[] { position })!;
            var key = Field(construction, "Key");
            var workplace = Field(construction, "Entity");
            if (NormalizeBuildingCategory(key) != address.Category ||
                (int)Field(key, "Key") != address.Key || SameEntity(workplace, _nullEntity) ||
                !HasWorkerSlots(manager, workplace))
                return null;
            return (workplace, manager);
        }

        private NativeWorkerCommand Enqueue(object manager, object workplace, object worker, bool adding)
        {
            var data = Activator.CreateInstance(adding ? _addCommandType : _removeCommandType)!;
            if (adding) SetField(data, "Entity", workplace);
            else
            {
                SetField(data, "WorkplaceEntity", workplace);
                SetField(data, "WorkerEntity", worker);
            }

            var command = _newEntity.Invoke(manager, null)!;
            try
            {
                if ((adding ? _addSlot : _removeSlot).Invoke(manager, new[] { command, data }) is not true ||
                    _tagCommand.Invoke(manager, new[] { command }) is not true)
                    throw new InvalidOperationException("The game did not enqueue the worker change.");
            }
            catch
            {
                _destroyEntity.Invoke(manager, new[] { command });
                throw;
            }
            return new NativeWorkerCommand(manager, command);
        }

        private object ResolveWorker(object manager, object workplace, WorkerIdentity? identity)
        {
            var managerType = _worldManager.PropertyType;
            var query = identity == null
                ? _allWorkers ??= new NativeEntityQuery(managerType, _worker.GetGenericArguments()[0])
                : _identifiedWorkers ??= new NativeEntityQuery(managerType, _worker.GetGenericArguments()[0],
                    _name.GetGenericArguments()[0], _age.GetGenericArguments()[0]);
            object? match = null;
            foreach (var candidate in query.Read(manager))
            {
                var worker = _worker.Invoke(manager, new[] { candidate })!;
                if (!SameEntity(Field(worker, "Workplace"), workplace)) continue;
                if (identity == null) return candidate;
                var name = ReadWorkerIdentity(manager, candidate);
                if (name.NameKey != identity.NameKey || name.Civilization != identity.Civilization ||
                    name.NameValue != identity.NameValue || name.Birth != identity.Birth) continue;
                if (match != null) return _nullEntity;
                match = candidate;
            }
            return match ?? _nullEntity;
        }

        private WorkerIdentity ReadWorkerIdentity(object manager, object worker)
        {
            var name = _name.Invoke(manager, new[] { worker })!;
            var age = _age.Invoke(manager, new[] { worker })!;
            return new WorkerIdentity
            {
                NameKey = Convert.ToInt32(Field(name, "Key")),
                Civilization = (int)Field(Field(name, "Civilization"), "ID"),
                NameValue = (int)Field(name, "Value"),
                Birth = (float)Field(age, "Birth")
            };
        }

        private object CurrentWorld() => OutlandersGameApi.Singleton(_worldType)
            ?? throw new InvalidOperationException("The sandbox is not open.");

        private static MethodInfo FindGenericEntityMethod(Type manager, string name, Type entity, int parameters) =>
            manager.GetMethods(Instance).Single(method => method.Name == name && method.IsGenericMethodDefinition &&
                method.GetParameters().Length == parameters && method.GetParameters()[0].ParameterType == entity);

        private static bool SameEntity(object left, object right) => Equals(left, right);
        private static int NormalizeBuildingCategory(object key)
        {
            var category = Convert.ToInt32(Field(key, "Category"));
            return category == 4 ? 3 : category;
        }
        private static object Field(object value, string name) => value.GetType().GetField(name, Instance)!.GetValue(value)!;
        private static void SetField(object value, string name, object fieldValue) =>
            value.GetType().GetField(name, Instance)!.SetValue(value, fieldValue);
    }
}

