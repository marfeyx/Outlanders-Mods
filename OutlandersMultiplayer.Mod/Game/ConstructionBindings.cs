using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

internal sealed class ConstructionBindings
{
    private const int CompletedBuilding = 0;
    private const int BuildingSite = 1;
    private const int PlantSite = 2;
    private static readonly BindingFlags Instance = OutlandersGameApi.Instance;
    private static readonly BindingFlags Static = OutlandersGameApi.Static;

    private readonly Type _world;
    private readonly Type _priorityType;
    private readonly Type _completionJob;
    private readonly Type _position;
    private readonly object _nullEntity;
    private readonly PropertyInfo _worldBounds;
    private readonly PropertyInfo _manager;
    private readonly PropertyInfo _clock;
    private readonly PropertyInfo _activeWorld;
    private readonly PropertyInfo _selectedEntities;
    private readonly PropertyInfo _updateSelection;
    private readonly PropertyInfo _listLength;
    private readonly PropertyInfo _listItem;
    private readonly PropertyInfo _realTime;
    private readonly PropertyInfo _jobSystem;
    private readonly PropertyInfo _jobClock;
    private readonly PropertyInfo _panelSelection;
    private readonly MethodInfo _getSelectionSystem;
    private readonly MethodInfo _getConstructionSystem;
    private readonly MethodInfo _withinBounds;
    private readonly MethodInfo _getConstruction;
    private readonly MethodInfo _exists;
    private readonly MethodInfo _priorityChanged;
    private readonly MethodInfo _addPriority;
    private readonly MethodInfo _removePriority;
    private readonly MethodInfo _hasPriority;
    private readonly MethodInfo _hasPaused;
    private readonly MethodInfo _removePaused;
    private readonly MethodInfo _hasBuildSite;
    private readonly MethodInfo _hasGridPosition;
    private readonly MethodInfo _getBuildSite;
    private readonly MethodInfo _getPosition;
    private readonly MethodInfo _getRotation;
    private readonly MethodInfo _getResources;
    private readonly MethodInfo _complete;
    private NativeEntityQuery? _existingSites;
    private NativeEntityQuery? _existingBuildings;
    private readonly Type _buildingComponent;

    internal MethodInfo TogglePriority { get; }
    internal MethodInfo RefreshSitePanel { get; }
    internal MethodInfo RunCompletionJob { get; }

    internal readonly record struct Lookup(object World, object Manager, object Bounds);

    internal ConstructionBindings(Assembly game)
    {
        Type GameType(string name) => OutlandersGameApi.RequireType(game, name);
        _world = GameType("WorldBehaviour");
        _worldBounds = OutlandersGameApi.RequireProperty(_world, "worldBounds", Instance);
        _manager = OutlandersGameApi.RequireProperty(_world, "EntityManager", Instance);
        _clock = OutlandersGameApi.RequireProperty(_world, "Clock", Instance);
        var manager = _manager.PropertyType;
        var entity = manager.Assembly.GetType("Unity.Entities.Entity", throwOnError: true)!;
        _nullEntity = OutlandersGameApi.RequireProperty(entity, "Null", Static).GetValue(null)!;
        _exists = OutlandersGameApi.RequireMethod(manager, "Exists", Instance, entity);

        _getConstruction = GameType("Maps").GetMethods(Static).Single(method => method.Name == "GetConstruction");
        _position = _getConstruction.GetParameters()[0].ParameterType;
        _withinBounds = OutlandersGameApi.RequireMethod(_worldBounds.PropertyType, "WithinBounds", Instance, _position);
        var panel = GameType("SitePanel");
        TogglePriority = OutlandersGameApi.RequireMethod(panel, "TogglePriority", Instance, typeof(bool));
        RefreshSitePanel = OutlandersGameApi.RequireMethod(panel, "Refresh", Instance, entity, GameType("LaborReceptor"), typeof(int));
        _panelSelection = OutlandersGameApi.RequireProperty(panel, "SelectedEntity", Instance);
        _priorityChanged = OutlandersGameApi.RequireMethod(GameType("GameEvents"), "PriorityChanged", Static);
        var getComponent = GenericEntityMethod(manager, "GetComponentData", entity, 1);
        _getPosition = getComponent.MakeGenericMethod(GameType("GridPosition"));
        _getRotation = getComponent.MakeGenericMethod(GameType("GridRotation"));
        _getBuildSite = getComponent.MakeGenericMethod(GameType("BuildSite"));
        _buildingComponent = GameType("Building");
        var hasComponent = GenericEntityMethod(manager, "HasComponent", entity, 1);
        _hasBuildSite = hasComponent.MakeGenericMethod(GameType("BuildSite"));
        _hasGridPosition = hasComponent.MakeGenericMethod(GameType("GridPosition"));
        _priorityType = GameType("Priority");
        _hasPriority = hasComponent.MakeGenericMethod(_priorityType);
        _addPriority = GenericEntityMethod(manager, "AddComponentData", entity, 2).MakeGenericMethod(_priorityType);
        _removePriority = GenericEntityMethod(manager, "RemoveComponent", entity, 1).MakeGenericMethod(_priorityType);
        var paused = GameType("Paused");
        _hasPaused = hasComponent.MakeGenericMethod(paused);
        _removePaused = _removePriority.GetGenericMethodDefinition().MakeGenericMethod(paused);
        var time = Type.GetType("UnityEngine.Time, UnityEngine.CoreModule", throwOnError: true)!;
        _realTime = OutlandersGameApi.RequireProperty(time, "realtimeSinceStartup", Static);
        _getResources = GenericEntityMethod(manager, "GetBuffer", entity, 2).MakeGenericMethod(GameType("BuildingResource"));

        _activeWorld = OutlandersGameApi.RequireProperty(GameType("Context"), "ActiveWorld", Static);
        var getSystem = _activeWorld.PropertyType.GetMethods(Instance).Single(method =>
            method.Name == "GetExistingSystemManaged" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0);
        var selection = GameType("GroupableSelectionSystem");
        _getSelectionSystem = getSystem.MakeGenericMethod(selection);
        _selectedEntities = OutlandersGameApi.RequireProperty(selection, "SelectedEntities", Instance);
        _updateSelection = OutlandersGameApi.RequireProperty(selection, "UpdateSelectedList", Instance);
        var list = _selectedEntities.PropertyType;
        _listLength = OutlandersGameApi.RequireProperty(list, "Length", Instance);
        _listItem = OutlandersGameApi.RequireProperty(list, "Item", Instance);

        var construction = GameType("ConstructionSystem");
        _getConstructionSystem = getSystem.MakeGenericMethod(construction);
        _completionJob = construction.GetNestedTypes(Instance).Single(type =>
            type.Name.EndsWith("LambdaJob_2_Job", StringComparison.Ordinal));
        RunCompletionJob = OutlandersGameApi.RequireMethod(_completionJob, "RunWithStructuralChange", Instance,
            manager.Assembly.GetType("Unity.Entities.EntityQuery", throwOnError: true)!);
        _complete = _completionJob.GetMethod("OriginalLambdaBody", Instance)!;
        _jobSystem = OutlandersGameApi.RequireProperty(_completionJob, "__this", Instance);
        _jobClock = OutlandersGameApi.RequireProperty(_completionJob, "clock", Instance);
    }

    internal Lookup? BeginLookup()
    {
        var world = CurrentWorld();
        return world == null ? null : new Lookup(world, _manager.GetValue(world)!, _worldBounds.GetValue(world)!);
    }

    internal (object Entity, object Manager, bool Complete)? Read(BuildingAddress address) =>
        BeginLookup() is { } lookup ? Read(lookup, address) : null;

    internal (object Entity, object Manager, bool Complete)? Read(Lookup lookup, BuildingAddress address)
    {
        if (address.Category is not (BuildPlacementIntent.BuildingPrefabCategory or BuildPlacementIntent.PlantPrefabCategory))
            return null;
        var entry = ReadTile(lookup.Bounds, address.X, address.Y);
        if (entry == null || Key(entry) != (address.Category, address.Key)) return null;
        var constructionType = Convert.ToInt32(Field(entry, "ConstructionType"));
        if (constructionType is not (CompletedBuilding or BuildingSite or PlantSite)) return null;
        var entity = Field(entry, "Entity");
        if (Equals(entity, _nullEntity)) return null;
        var target = new[] { entity };
        if (_exists.Invoke(lookup.Manager, target) is not true ||
            _hasGridPosition.Invoke(lookup.Manager, target) is not true) return null;
        var point = Field(_getPosition.Invoke(lookup.Manager, target)!, "Value");
        if ((float)Field(point, "x") != address.X || (float)Field(point, "y") != address.Y) return null;
        return (entity, lookup.Manager, constructionType == CompletedBuilding);
    }

    internal object[] CaptureExistingEntities(Lookup lookup, bool buildings)
    {
        var position = _getPosition.GetGenericArguments()[0];
        var query = buildings
            ? _existingBuildings ??= new NativeEntityQuery(_manager.PropertyType, _buildingComponent, position)
            : _existingSites ??= new NativeEntityQuery(_manager.PropertyType, _getBuildSite.GetGenericArguments()[0], position);
        // Keep only managed entity handles between frames. The query and its Temp array are disposed here.
        return query.Read(lookup.Manager).ToArray();
    }

    internal (BuildingAddress Address, bool? Prioritized)? ReadExistingEntity(Lookup lookup, object entity, bool building)
    {
        var target = new[] { entity };
        if (_exists.Invoke(lookup.Manager, target) is not true ||
            _hasGridPosition.Invoke(lookup.Manager, target) is not true) return null;
        var point = Field(_getPosition.Invoke(lookup.Manager, target)!, "Value");
        var position = new[] { point };
        if (_withinBounds.Invoke(lookup.Bounds, position) is not true) return null;
        var entry = _getConstruction.Invoke(null, position)!;
        if (!Equals(Field(entry, "Entity"), entity)) return null;
        var type = Convert.ToInt32(Field(entry, "ConstructionType"));
        if (building ? type != CompletedBuilding : type is not (BuildingSite or PlantSite)) return null;
        var key = Key(entry);
        return Address(point, key) is { } address
            ? (address, building ? null : _hasPriority.Invoke(lookup.Manager, target) is true)
            : null;
    }

    internal float ReadRotation(object manager, object entity) =>
        (float)Field(_getRotation.Invoke(manager, new[] { entity })!, "Value");

    internal BuildingAddress? At(float x, float y)
    {
        if (BeginLookup() is not { } lookup) return null;
        var entry = ReadTile(lookup.Bounds, x, y);
        if (entry == null) return null;
        var entity = Field(entry, "Entity");
        return Equals(entity, _nullEntity) || _exists.Invoke(lookup.Manager, new[] { entity }) is not true
            ? null : Address(entry, lookup.Manager, entity);
    }

    private object? ReadTile(object bounds, float x, float y)
    {
        var point = Activator.CreateInstance(_position, new object[] { x, y });
        return _withinBounds.Invoke(bounds, new[] { point }) is true
            ? _getConstruction.Invoke(null, new[] { point }) : null;
    }

    internal IEnumerable<BuildingAddress> SelectedSites(object panel)
    {
        var world = CurrentWorld();
        var system = _getSelectionSystem.Invoke(_activeWorld.GetValue(null), null);
        if (world == null || system == null) yield break;
        var manager = _manager.GetValue(world)!;
        var panelEntity = _panelSelection.GetValue(panel)!;
        if (SelectedSite(manager, panelEntity) is { } panelAddress) yield return panelAddress;
        var selection = _selectedEntities.GetValue(system)!;
        var length = (int)_listLength.GetValue(selection)!;
        for (var i = 0; i < length; i++)
        {
            var entity = _listItem.GetValue(selection, new object[] { i })!;
            if (!Equals(entity, panelEntity) && SelectedSite(manager, entity) is { } address) yield return address;
        }
    }

    private BuildingAddress? SelectedSite(object manager, object entity)
    {
        if (Equals(entity, _nullEntity) || _exists.Invoke(manager, new[] { entity }) is not true ||
            _hasGridPosition.Invoke(manager, new[] { entity }) is not true) return null;
        var position = _getPosition.Invoke(manager, new[] { entity })!;
        var entry = _getConstruction.Invoke(null, new[] { Field(position, "Value") })!;
        var type = Convert.ToInt32(Field(entry, "ConstructionType"));
        return type is (BuildingSite or PlantSite) && Equals(Field(entry, "Entity"), entity) ? Address(entry, manager, entity) : null;
    }

    internal bool HasPriority(BuildingAddress address, bool expected) =>
        Read(address) is { Complete: false } site && (_hasPriority.Invoke(site.Manager, new[] { site.Entity }) is true) == expected &&
        (!expected || _hasPaused.Invoke(site.Manager, new[] { site.Entity }) is not true);

    internal bool SetPriority(BuildingAddress address, bool prioritized)
    {
        if (Read(address) is not { Complete: false } site) return false;
        var changed = false;
        var target = new[] { site.Entity };
        if ((_hasPriority.Invoke(site.Manager, target) is true) != prioritized)
        {
            if (prioritized)
            {
                var priority = Activator.CreateInstance(_priorityType)!;
                _priorityType.GetField("PrioritizedTime", Instance)!.SetValue(priority, _realTime.GetValue(null));
                changed = _addPriority.Invoke(site.Manager, new[] { site.Entity, priority }) is true;
            }
            else changed = _removePriority.Invoke(site.Manager, target) is true;
        }
        // The site's native priority toggle also resumes paused construction.
        if (prioritized && _hasPaused.Invoke(site.Manager, target) is true)
            changed |= _removePaused.Invoke(site.Manager, target) is true;
        return changed;
    }

    internal void NotifyPriorityChanged()
    {
        var system = _getSelectionSystem.Invoke(_activeWorld.GetValue(null), null);
        if (system != null) _updateSelection.SetValue(system, true);
        _priorityChanged.Invoke(null, null);
    }

    internal bool TryFinish(BuildingAddress address)
    {
        if (address.Category != BuildPlacementIntent.BuildingPrefabCategory ||
            Read(address) is not { Complete: false } site ||
            _hasBuildSite.Invoke(site.Manager, new[] { site.Entity }) is not true)
            return false;
        var system = _getConstructionSystem.Invoke(_activeWorld.GetValue(null), null);
        if (system == null) return false;
        var job = Activator.CreateInstance(_completionJob)!;
        _jobSystem.SetValue(job, system);
        _jobClock.SetValue(job, _clock.GetValue(CurrentWorld()));
        // Use the game's own transition, including old site, map and visual cleanup.
        _complete.Invoke(job, new[]
        {
            site.Entity, _getBuildSite.Invoke(site.Manager, new[] { site.Entity }),
            _getPosition.Invoke(site.Manager, new[] { site.Entity }),
            _getRotation.Invoke(site.Manager, new[] { site.Entity }),
            _getResources.Invoke(site.Manager, new[] { site.Entity, false })
        });
        return true;
    }

    private BuildingAddress? Address(object entry, object manager, object entity)
    {
        var key = Key(entry);
        if (key.Category is not (BuildPlacementIntent.BuildingPrefabCategory or BuildPlacementIntent.PlantPrefabCategory))
            return null;
        var point = Field(_getPosition.Invoke(manager, new[] { entity })!, "Value");
        return Address(point, key);
    }

    private static BuildingAddress? Address(object point, (int Category, int Key) key) =>
        key.Category is (BuildPlacementIntent.BuildingPrefabCategory or BuildPlacementIntent.PlantPrefabCategory)
            ? new BuildingAddress((float)Field(point, "x"), (float)Field(point, "y"), key.Category, key.Key) : null;

    internal static (int Category, int Key) Key(object entry)
    {
        var key = Field(entry, "Key");
        var category = Convert.ToInt32(Field(key, "Category"));
        return (category switch { 4 => 3, 10 => 9, _ => category }, (int)Field(key, "Key"));
    }

    private object? CurrentWorld() => OutlandersGameApi.Singleton(_world);

    private static MethodInfo GenericEntityMethod(Type manager, string name, Type entity, int count) =>
        manager.GetMethods(Instance).Single(method => method.Name == name && method.IsGenericMethodDefinition &&
            method.GetParameters().Length == count && method.GetParameters()[0].ParameterType == entity);

    private static object Field(object value, string name) => value.GetType().GetField(name, Instance)!.GetValue(value)!;
}
