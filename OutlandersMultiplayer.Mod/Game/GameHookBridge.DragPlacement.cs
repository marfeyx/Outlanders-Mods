using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge
{
    private DragPlacementBinding? _dragPlacement;
    [ThreadStatic]
    private static NativeDrag? _nativeDrag;

    private void InstallDragPlacementHook(Assembly game, Type placementSystem)
    {
        var place = placementSystem.GetMethods(OutlandersGameApi.Instance)
            .Single(method => method.Name == "PlaceMultipleSites" && method.GetParameters().Length == 1);
        _dragPlacement = new DragPlacementBinding(placementSystem, place.GetParameters()[0].ParameterType);
        var add = OutlandersGameApi.RequireType(game, "Maps").GetMethods(OutlandersGameApi.Static)
            .Single(method => method.Name == "AddConstruction" && method.GetParameters().Length == 2);
        HarmonyMethod Hook(string name) => new(typeof(GameHookBridge).GetMethod(name, OutlandersGameApi.Static)!);
        _harmony.Patch(add, postfix: Hook(nameof(NativeConstructionAdded)));
        _harmony.Patch(place, prefix: Hook(nameof(PlaceMultipleSitesPrefix)),
            postfix: Hook(nameof(PlaceMultipleSitesPostfix)), finalizer: Hook(nameof(EndNativeDrag)));
    }

    private sealed record NativeDrag(NativeDrag? Previous, int Category, int Key, float Width, float Height)
    {
        internal Dictionary<(float X, float Y), BuildPlacementIntent> Placements { get; } = new();
    }

    private static bool PlaceMultipleSitesPrefix(object __instance, object[] __args, out NativeDrag? __state)
    {
        __state = null;
        var bridge = _active;
        if (bridge == null || _applyingAcceptedCommand > 0 || __args.Length != 1) return true;
        return bridge.CaptureDraggedPlacement(__instance, __args[0], out __state);
    }

    private static void NativeConstructionAdded(object[] __args)
    {
        if (_nativeDrag is not { } drag || _active?._construction is not { } construction) return;
        try
        {
            if (ConstructionBindings.Key(__args[1]) != (drag.Category, drag.Key)) return;
            var point = __args[0];
            var x = (float)point.GetType().GetField("x")!.GetValue(point)!;
            var y = (float)point.GetType().GetField("y")!.GetValue(point)!;
            if (construction.Read(new BuildingAddress(x, y, drag.Category, drag.Key)) == null) return;
            drag.Placements[(x, y)] = new BuildPlacementIntent
            {
                Category = drag.Category, Key = drag.Key, PositionX = x, PositionY = y,
                SizeX = drag.Width, SizeY = drag.Height
            };
        }
        catch (Exception error)
        {
            _active?._log("Could not track a native dragged building tile. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private static void EndNativeDrag(NativeDrag? __state)
    {
        if (__state != null && ReferenceEquals(_nativeDrag, __state)) _nativeDrag = __state.Previous;
    }

    private static void PlaceMultipleSitesPostfix(NativeDrag? __state, bool __runOriginal)
    {
        EndNativeDrag(__state);
        if (!__runOriginal || __state == null || _active is not { } bridge) return;
        foreach (var batch in __state.Placements.Values.Chunk(BuildPlacementBatchIntent.MaxPlacements))
        {
            if (!bridge.PublishNativePlacement(BuildPlacementBatchIntent.CommandType,
                () => new BuildPlacementBatchIntent { Placements = batch }.ToJson()))
                break;
        }
    }

    private bool CaptureDraggedPlacement(object system, object state, out NativeDrag? nativePlacement)
    {
        nativePlacement = null;
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;
        try
        {
            if (_controller.IsHost)
            {
                _nativeDrag = nativePlacement = _dragPlacement!.BeginNative(state, _nativeDrag);
                return true;
            }
            var placements = _dragPlacement!.Capture(system, state);
            foreach (var batch in placements.Chunk(BuildPlacementBatchIntent.MaxPlacements))
            {
                if (!SendGameIntent(BuildPlacementBatchIntent.CommandType,
                    new BuildPlacementBatchIntent { Placements = batch }.ToJson()))
                {
                    _controller.State.SetNotice("Could not send all of the dragged building tiles to the host.");
                    break;
                }
            }
        }
        catch (Exception error)
        {
            _controller.State.SetNotice("Could not share the building drag. " + OutlandersGameApi.ErrorMessage(error));
        }
        return _controller.IsHost;
    }

    private sealed class DragPlacementBinding
    {
        private const int MaxDragTiles = 8192;
        private readonly PropertyInfo _isLine;
        private readonly PropertyInfo _line;
        private readonly FieldInfo _key;
        private readonly FieldInfo _dimensions;
        private readonly FieldInfo _keyCategory;
        private readonly FieldInfo _keyId;
        private readonly FieldInfo _width;
        private readonly FieldInfo _height;
        private readonly FieldInfo _start;
        private readonly FieldInfo _end;
        private readonly MethodInfo _linePositions;
        private readonly MethodInfo _areaPositions;
        private readonly MethodInfo _convertAreaValidator;
        private readonly Delegate _validArea;
        private object? _nativeAreaValidator;

        internal DragPlacementBinding(Type system, Type state)
        {
            var instance = OutlandersGameApi.Instance;
            var @static = OutlandersGameApi.Static;
            _isLine = OutlandersGameApi.RequireProperty(state, "Line", instance);
            _line = OutlandersGameApi.RequireProperty(system, "line", instance);
            _key = state.GetField("Key", instance)!;
            _dimensions = state.GetField("PlaceableDimensions", instance)!;
            _start = state.GetField("SelectionStart", instance)!;
            _end = state.GetField("SelectionEnd", instance)!;
            var int2 = _dimensions.FieldType;
            _keyCategory = _key.FieldType.GetField("Category", instance)!;
            _keyId = _key.FieldType.GetField("Key", instance)!;
            _width = int2.GetField("x", instance)!;
            _height = int2.GetField("y", instance)!;
            _linePositions = OutlandersGameApi.RequireMethod(system, "LineBuildPositions", @static, _line.PropertyType, int2);
            _areaPositions = system.GetMethods(@static)
                .Single(method => method.Name == "AreaBuildPositions" && method.GetParameters().Length == 4);
            var areaValid = OutlandersGameApi.RequireMethod(system, "AreaSelectedAndValidStrict", @static,
                typeof(int), typeof(int), int2);
            _validArea = areaValid.CreateDelegate(typeof(Func<,,,>).MakeGenericType(typeof(int), typeof(int), int2, typeof(bool)));
            var delegateSupport = Type.GetType("Il2CppInterop.Runtime.DelegateSupport, Il2CppInterop.Runtime", throwOnError: true)!;
            _convertAreaValidator = delegateSupport.GetMethod("ConvertDelegate", @static)!
                .MakeGenericMethod(_areaPositions.GetParameters()[3].ParameterType);
        }

        internal NativeDrag BeginNative(object state, NativeDrag? previous)
        {
            var size = _dimensions.GetValue(state)!;
            var key = _key.GetValue(state)!;
            return new NativeDrag(previous, Convert.ToInt32(_keyCategory.GetValue(key)), Convert.ToInt32(_keyId.GetValue(key)),
                Convert.ToSingle(_width.GetValue(size)), Convert.ToSingle(_height.GetValue(size)));
        }

        internal List<BuildPlacementIntent> Capture(object system, object state)
        {
            var size = _dimensions.GetValue(state)!;
            var blueprint = BeginNative(state, null);
            var line = _isLine.GetValue(state) is true;
            var iterator = line
                ? _linePositions.Invoke(null, new[] { _line.GetValue(system), size })
                : _areaPositions.Invoke(null, new[]
                {
                    _start.GetValue(state), _end.GetValue(state), size,
                    _nativeAreaValidator ??= _convertAreaValidator.Invoke(null, new object[] { _validArea })
                });
            if (iterator == null) throw new InvalidOperationException("The game did not provide valid placement positions.");
            var iteratorType = iterator.GetType();
            var moveNext = iteratorType.GetMethod("MoveNext", OutlandersGameApi.Instance);
            var current = iteratorType.GetProperty("Current", OutlandersGameApi.Instance);
            if (moveNext == null || current == null)
            {
                var name = line ? "_LineBuildPositions_d__" : "_AreaBuildPositions_d__";
                var generated = system.GetType().GetNestedTypes(OutlandersGameApi.Instance)
                    .Single(type => type.Name.StartsWith(name, StringComparison.Ordinal));
                var cast = iteratorType.GetMethods(OutlandersGameApi.Instance)
                    .Single(method => method.Name == "Cast" && method.IsGenericMethodDefinition && method.GetParameters().Length == 0);
                iterator = cast.MakeGenericMethod(generated).Invoke(iterator, null)!;
                iteratorType = generated;
                moveNext = generated.GetMethod("MoveNext", OutlandersGameApi.Instance)!;
                current = generated.GetProperty("__2__current", OutlandersGameApi.Instance)!;
            }
            var dispose = iteratorType.GetMethod("Dispose", OutlandersGameApi.Instance)
                ?? iteratorType.GetMethod("System_IDisposable_Dispose", OutlandersGameApi.Instance);
            var placements = new List<BuildPlacementIntent>();
            var seen = new HashSet<(float, float)>();
            FieldInfo? pointX = null;
            FieldInfo? pointY = null;
            try
            {
                while (moveNext.Invoke(iterator, null) is true)
                {
                    var point = current.GetValue(iterator)!;
                    pointX ??= point.GetType().GetField("x", OutlandersGameApi.Instance)!;
                    pointY ??= point.GetType().GetField("y", OutlandersGameApi.Instance)!;
                    var x = Convert.ToSingle(pointX.GetValue(point));
                    var y = Convert.ToSingle(pointY.GetValue(point));
                    if (!seen.Add((x, y))) continue;
                    if (placements.Count >= MaxDragTiles)
                        throw new InvalidOperationException("Drag a smaller area to share this placement.");
                    placements.Add(new BuildPlacementIntent
                    {
                        Category = blueprint.Category, Key = blueprint.Key, PositionX = x, PositionY = y,
                        SizeX = blueprint.Width, SizeY = blueprint.Height
                    });
                }
            }
            finally
            {
                dispose?.Invoke(iterator, null);
            }
            return placements;
        }
    }
}
