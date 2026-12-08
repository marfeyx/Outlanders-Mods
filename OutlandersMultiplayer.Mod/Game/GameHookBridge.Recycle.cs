using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge
{
    private RecycleBindings? _recycle;
    private bool _publishingNativeRecycle;
    private readonly Dictionary<BuildingAddress, PendingRemoval> _guestRemovals = new();

    private void TryInstallRecycleHook(Assembly game)
    {
        if (_construction == null) return;
        try
        {
            _recycle = new RecycleBindings(game);
            var type = typeof(GameHookBridge);
            _harmony.Patch(_recycle.AddDestroySite,
                prefix: new HarmonyMethod(type.GetMethod(nameof(NativeRecyclePrefix), OutlandersGameApi.Static)!),
                postfix: new HarmonyMethod(type.GetMethod(nameof(NativeRecyclePostfix), OutlandersGameApi.Static)!));
        }
        catch (Exception error)
        {
            _recycle = null;
            _log("Could not install shared recycling. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private static bool NativeRecyclePrefix(object[] __args, out RecycleIntent? __state)
    {
        __state = null;
        var bridge = _active;
        if (bridge?._recycle == null || !bridge._controller.IsSharedWorld ||
            bridge._controller.LocalPlayerId == 0 || _applyingAcceptedCommand > 0) return true;

        try
        {
            bridge.ResetConstructionStateIfNeeded();
            var address = bridge._recycle.AddressOf(__args[0], __args[1], __args[2]);
            if (bridge._construction!.Read(address) is not { } site || !Equals(site.Entity, __args[1]))
            {
                if (!bridge._controller.IsHost)
                    bridge._controller.State.SetNotice("That building has changed. Select it again to recycle it.");
                return bridge._controller.IsHost;
            }
            var request = new RecycleIntent(address, bridge.PlacementVersion(address));
            if (bridge._controller.IsHost)
            {
                __state = request;
                return true;
            }
            bridge.SendGameIntent(RecycleIntent.CommandType, JsonSerializer.Serialize(request));
        }
        catch (Exception error)
        {
            bridge._controller.State.SetNotice("Could not share the recycle action. " + OutlandersGameApi.ErrorMessage(error));
            return bridge._controller.IsHost;
        }
        return false;
    }

    private static void NativeRecyclePostfix(RecycleIntent? __state)
    {
        if (__state == null || _active is not { } bridge) return;
        bridge._publishingNativeRecycle = true;
        try
        {
            bridge.SendGameIntent(RecycleIntent.CommandType, JsonSerializer.Serialize(__state));
        }
        finally { bridge._publishingNativeRecycle = false; }
    }

    private static RecycleIntent ReadRecycle(CommandEnvelope command)
    {
        var intent = JsonSerializer.Deserialize<RecycleIntent>(command.JsonPayload);
        if (intent == null || !intent.Address.IsValid || intent.Address.Category != BuildPlacementIntent.BuildingPrefabCategory)
            throw new InvalidDataException("Invalid building to recycle.");
        return intent;
    }

    private string? ValidateRecycleIntent(CommandEnvelope command)
    {
        if (_recycle == null) return "Building recycle sharing is unavailable.";
        var intent = ReadRecycle(command);
        if (_publishingNativeRecycle && command.PlayerId == 1) return null;
        if (PlacementVersion(intent.Address) != intent.PlacementId)
            return "That building has been replaced. Select it again to recycle it.";
        if (_removedBuildings.ContainsKey(intent.Address))
            return "That building is already being recycled.";
        if (_construction!.Read(intent.Address) is not { } site || !_recycle.CanRecycle(intent.Address, site))
            return "That building cannot be recycled in the host world.";
        return null;
    }

    private string? ApplyRecycleIntent(CommandEnvelope command)
    {
        var intent = ReadRecycle(command);
        if (_recycle == null) return "Building recycle sharing is unavailable.";
        ResetConstructionStateIfNeeded();
        if (!_controller.IsHost && PlacementVersion(intent.Address) > intent.PlacementId) return null;
        var removal = new SharedConstruction(intent.Address, null, null, null, null, null, Removed: true,
            PlacementId: intent.PlacementId, Recycled: true);

        if (_controller.IsHost)
        {
            if (!_publishingNativeRecycle && !ApplyNativeRecycle(removal.Address))
                return "The building disappeared before it could be recycled.";
            RememberRemoval(removal);
            QueueConstructionDelta(removal);
        }
        else
        {
            // Stop any queued placement repair before touching the native world.
            RememberRemoval(removal);
            ScheduleGuestRemoval(removal);
            _nextConstructionUpdate = 0;
        }
        return null;
    }

    private bool ApplyNativeRecycle(BuildingAddress address)
    {
        var site = _construction!.Read(address);
        if (site == null) return false;
        _applyingAcceptedCommand++;
        try { _recycle!.Schedule(address, site.Value); }
        finally { _applyingAcceptedCommand--; }
        NotifyRecycleScheduled();
        return true;
    }

    private void ScheduleGuestRemoval(SharedConstruction removal)
    {
        QueueConstructionRepair(removal.Address);
        if (removal.Address.Category != BuildPlacementIntent.BuildingPrefabCategory || _recycle == null) return;
        if (!_guestRemovals.TryGetValue(removal.Address, out var existing))
            _guestRemovals[removal.Address] = new PendingRemoval(removal.PlacementId);
        else if (existing.PlacementId < removal.PlacementId)
            _guestRemovals[removal.Address] = existing with { PlacementId = removal.PlacementId };
    }

    private bool ReconcileGuestRemoval(BuildingAddress address)
    {
        if (!_guestRemovals.TryGetValue(address, out var pending)) return true;
        var site = _construction!.Read(address);
        if (site == null)
        {
            _guestRemovals.Remove(address);
            return true;
        }

        // A replacement can arrive before the native destruction finishes. Keep
        // its repair waiting and issue the native destruction only once per entity.
        if (Equals(pending.IssuedFor, site.Value.Entity)) return false;
        _applyingAcceptedCommand++;
        try { _recycle!.Schedule(address, site.Value); }
        finally { _applyingAcceptedCommand--; }
        pending.IssuedFor = site.Value.Entity;
        NotifyRecycleScheduled();
        return false;
    }

    private void NotifyRecycleScheduled()
    {
        try { _recycle!.NotifyScheduled(); }
        catch (Exception error)
        {
            // The structural change has already committed and still needs to
            // be published if the local placement notification is unavailable.
            _log("The game could not notify the UI about a recycled building. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private sealed record PendingRemoval(ulong PlacementId)
    {
        internal object? IssuedFor { get; set; }
    }

    private sealed class RecycleBindings
    {
        private static readonly BindingFlags Instance = OutlandersGameApi.Instance;
        private static readonly BindingFlags Static = OutlandersGameApi.Static;
        private readonly Type _world;
        private readonly Type _buildingType;
        private readonly Type _amount;
        private readonly PropertyInfo _clock;
        private readonly PropertyInfo _activeWorld;
        private readonly MethodInfo _getSelection;
        private readonly MethodInfo _gridPosition;
        private readonly MethodInfo _canRecycleBuilding;
        private readonly MethodInfo _canRecycleSite;
        private readonly MethodInfo _placeSite;

        internal MethodInfo AddDestroySite { get; }

        internal RecycleBindings(Assembly game)
        {
            Type Type(string name) => OutlandersGameApi.RequireType(game, name);
            _world = Type("WorldBehaviour");
            _clock = OutlandersGameApi.RequireProperty(_world, "Clock", Instance);
            _placeSite = OutlandersGameApi.RequireMethod(_world, "PlaceSite", Instance);
            var manager = OutlandersGameApi.RequireProperty(_world, "EntityManager", Instance).PropertyType;
            var entity = manager.Assembly.GetType("Unity.Entities.Entity", throwOnError: true)!;
            _buildingType = Type("BuildingType");
            _amount = Type("BuildingAmount");
            AddDestroySite = OutlandersGameApi.RequireMethod(Type("DestroyDataHelper"), "AddDestroySite", Static,
                manager, entity, _buildingType, _clock.PropertyType);
            _gridPosition = manager.GetMethods(Instance).Single(method =>
                method.Name == "GetComponentData" && method.IsGenericMethodDefinition &&
                method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == entity)
                .MakeGenericMethod(Type("GridPosition"));
            var selection = Type("DestroySelectionSystem");
            _canRecycleBuilding = OutlandersGameApi.RequireMethod(selection, "CanDestroyBuilding", Static, manager, entity, _amount);
            _canRecycleSite = OutlandersGameApi.RequireMethod(selection, "CanDestroyBuildSite", Instance, entity, _buildingType);
            _activeWorld = OutlandersGameApi.RequireProperty(Type("Context"), "ActiveWorld", Static);
            _getSelection = _activeWorld.PropertyType.GetMethods(Instance).Single(method =>
                method.Name == "GetExistingSystemManaged" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0)
                .MakeGenericMethod(selection);
        }

        internal BuildingAddress AddressOf(object manager, object entity, object type)
        {
            var grid = _gridPosition.Invoke(manager, new[] { entity })!;
            var point = grid.GetType().GetField("Value", Instance)!.GetValue(grid)!;
            return new BuildingAddress((float)point.GetType().GetField("x", Instance)!.GetValue(point)!,
                (float)point.GetType().GetField("y", Instance)!.GetValue(point)!,
                BuildPlacementIntent.BuildingPrefabCategory, Convert.ToInt32(type));
        }

        internal bool CanRecycle(BuildingAddress address, (object Entity, object Manager, bool Complete) site)
        {
            if (site.Complete)
                return _canRecycleBuilding.Invoke(null, new[] { site.Manager, site.Entity, Activator.CreateInstance(_amount) }) is true;
            var selection = _getSelection.Invoke(_activeWorld.GetValue(null), null);
            return selection != null && _canRecycleSite.Invoke(selection, new[] { site.Entity, Enum.ToObject(_buildingType, address.Key) }) is true;
        }

        internal void Schedule(BuildingAddress address, (object Entity, object Manager, bool Complete) site)
        {
            var world = OutlandersGameApi.Singleton(_world)
                ?? throw new InvalidOperationException("The sandbox is not open.");
            AddDestroySite.Invoke(null, new[] { site.Manager, site.Entity, Enum.ToObject(_buildingType, address.Key), _clock.GetValue(world) });
        }

        internal void NotifyScheduled() => _placeSite.Invoke(OutlandersGameApi.Singleton(_world), null);
    }
}
