using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge : IDisposable
{
    private const string HarmonyId = "marfeyx.outlanders-multiplayer.gameplay";
    private readonly MultiplayerController _controller;
    private readonly Action<string> _log;
    private readonly bool _enableDiagnosticScanning;
    private readonly HarmonyLib.Harmony _harmony = new(HarmonyId);
    private Type? _sitePlacementType;
    private Type? _worldType;
    private Type? _spawnType;
    private Type? _prefabKeyType;
    private Type? _prefabCategoryType;
    private Type? _float2Type;
    private MethodInfo? _placeOneSite;
    private MethodInfo? _placementDefinition;
    private ReflectionBuildPlacementCodec? _placementCodec;
    private PlacementRules? _placementRules;
    private int _frames;
    private bool _installed;
    private bool _diagnosticsRun;
    private bool _reportedInstallFailure;
    private long _lastIntentTick;

    [ThreadStatic]
    private static int _applyingAcceptedCommand;

    [ThreadStatic]
    private static int _publishingNativePlacement;

    private static GameHookBridge? _active;

    public GameHookBridge(MultiplayerController controller, Action<string> log, bool enableDiagnosticScanning = false)
    {
        _controller = controller;
        _log = log;
        _enableDiagnosticScanning = enableDiagnosticScanning;
    }

    public void InstallInstrumentation()
    {
        _active = this;
        _controller.PlayerIntentValidating += ValidateIntent;
        _controller.ApplyingAcceptedCommand += ApplyAcceptedCommand;
        _controller.WorldClockReceived += ApplyWorldClock;
        _controller.ConstructionUpdateRequested += RequestFullConstructionUpdate;
        _controller.ConstructionUpdateReceived += ReceiveConstructionUpdate;
        if (!TryInstallPlacementHook())
        {
            _log("Outlanders build-placement types are not loaded yet; hook installation will retry during updates.");
        }
    }

    public void Update()
    {
        _frames++;
        if (!_installed && !_reportedInstallFailure && _frames % 60 == 0)
        {
            TryInstallPlacementHook();
        }

        UpdateClockSync();
        UpdateSharedConstruction();

        if (_enableDiagnosticScanning && !_diagnosticsRun && _frames >= 600)
        {
            _diagnosticsRun = true;
            RunDiagnosticScan();
        }
    }

    public void Dispose()
    {
        _controller.PlayerIntentValidating -= ValidateIntent;
        _controller.ApplyingAcceptedCommand -= ApplyAcceptedCommand;
        _controller.WorldClockReceived -= ApplyWorldClock;
        _controller.ConstructionUpdateRequested -= RequestFullConstructionUpdate;
        _controller.ConstructionUpdateReceived -= ReceiveConstructionUpdate;
        if (_active == this) _active = null;
        _harmony.UnpatchSelf();
        _installed = false;
    }

    private bool TryInstallPlacementHook()
    {
        if (_installed) return true;
        var gameAssembly = OutlandersGameApi.GameAssembly;
        if (gameAssembly == null) return false;

        _sitePlacementType = OutlandersGameApi.FindType(gameAssembly, "SitePlacementSystem");
        _worldType = OutlandersGameApi.FindType(gameAssembly, "WorldBehaviour");
        _prefabKeyType = OutlandersGameApi.FindType(gameAssembly, "PrefabKey");
        _prefabCategoryType = OutlandersGameApi.FindType(gameAssembly, "PrefabCategory");
        _float2Type = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("Unity.Mathematics.float2", throwOnError: false))
            .FirstOrDefault(type => type != null);
        _placeOneSite = _sitePlacementType?
            .GetMethods(OutlandersGameApi.Instance)
            .SingleOrDefault(method => method.Name == "PlaceOneSite" && method.GetParameters().Length == 1);
        _spawnType = _placeOneSite?.GetParameters()[0].ParameterType;

        if (_sitePlacementType == null || _worldType == null || _prefabKeyType == null || _prefabCategoryType == null ||
            _float2Type == null || _placeOneSite == null || _spawnType == null)
        {
            return false;
        }

        _placementCodec = new ReflectionBuildPlacementCodec(_spawnType, _prefabKeyType, _prefabCategoryType, _float2Type);

        try
        {
            PatchPlacement(_placeOneSite, nameof(PlaceOneSitePrefix), nameof(PlaceOneSitePostfix));
            _placementDefinition = OutlandersGameApi.RequireMethod(_worldType, "PlaceableDefinitionFor",
                OutlandersGameApi.Instance, _prefabKeyType);
            try { _placementRules = new PlacementRules(gameAssembly, _worldType, _float2Type, _placementDefinition.ReturnType); }
            catch (Exception error) { _log("Could not bind Sandbox placement validation. " + OutlandersGameApi.ErrorMessage(error)); }
            try { InstallClockHooks(_worldType); }
            catch (Exception error) { _log("Could not install shared clock hooks. " + OutlandersGameApi.ErrorMessage(error)); }
            try { InstallDragPlacementHook(gameAssembly, _sitePlacementType); }
            catch (Exception error) { _log("Could not install drag placement. " + OutlandersGameApi.ErrorMessage(error)); }
            TryInstallWorkerHooks(gameAssembly);
            TryInstallConstructionHooks(gameAssembly);
            TryInstallRecycleHook(gameAssembly);
            _installed = true;
            _log("Installed Sandbox placement hooks.");
            return true;
        }
        catch (Exception error)
        {
            _harmony.UnpatchSelf();
            if (!_reportedInstallFailure)
            {
                _reportedInstallFailure = true;
                _log("Could not install Sandbox gameplay hooks. " + OutlandersGameApi.ErrorMessage(error));
            }
            return false;
        }
    }

    private void PatchPrefix(MethodInfo original, string name)
    {
        var prefix = typeof(GameHookBridge).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        _harmony.Patch(original, prefix: new HarmonyMethod(prefix));
    }

    private void PatchPlacement(MethodInfo original, string prefix, string postfix)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        _harmony.Patch(original, prefix: new HarmonyMethod(typeof(GameHookBridge).GetMethod(prefix, flags)!),
            postfix: new HarmonyMethod(typeof(GameHookBridge).GetMethod(postfix, flags)!));
    }

    private static bool PlaceOneSitePrefix(object[] __args, out BuildPlacementIntent? __state)
    {
        __state = null;
        var bridge = _active;
        if (bridge == null || _applyingAcceptedCommand > 0 || __args.Length != 1)
            return true;

        return bridge.CaptureLocalPlacement(__args[0], out __state);
    }

    private static void PlaceOneSitePostfix(BuildPlacementIntent? __state, bool __runOriginal)
    {
        if (__runOriginal && __state != null && _active is { } bridge &&
            (bridge._construction == null || bridge.WasSiteCreated(BuildingAddress.From(__state))))
            bridge.PublishNativePlacement(BuildPlacementIntent.CommandType, () => __state.ToJson());
    }

    private bool CaptureLocalPlacement(object spawn, out BuildPlacementIntent? nativePlacement)
    {
        nativePlacement = null;
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;
        try
        {
            var placement = _placementCodec!.Capture(spawn);
            if (_controller.IsHost)
            {
                nativePlacement = placement;
                return true;
            }
            if (!SendGameIntent(BuildPlacementIntent.CommandType, placement.ToJson()))
                _controller.State.SetNotice("Could not send the building placement to the host.");
        }
        catch (Exception ex)
        {
            var message = $"Could not share the building placement. {Unwrap(ex).Message}";
            _controller.State.SetNotice(message);
            _log(message);
        }
        return _controller.IsHost;
    }

    private bool PublishNativePlacement(string commandType, Func<string> payload)
    {
        try
        {
            _publishingNativePlacement++;
            return SendGameIntent(commandType, payload());
        }
        catch (Exception error)
        {
            var message = "Could not share the native building placement. " + Unwrap(error).Message;
            _controller.State.SetNotice(message);
            _log(message);
            return false;
        }
        finally
        {
            _publishingNativePlacement--;
        }
    }

    private string? ValidateIntent(CommandEnvelope command)
    {
        if (command.CommandType == SimulationClockState.SpeedCommandType)
            return ValidateSpeedIntent(command);
        if (command.CommandType == WorkerSlotIntent.CommandType)
            return ValidateWorkerIntent(command);
        if (command.CommandType == SitePriorityIntent.CommandType)
            return ValidatePriorityIntent(command);
        if (command.CommandType == RecycleIntent.CommandType)
            return ValidateRecycleIntent(command);
        if (command.CommandType == BuildPlacementIntent.CommandType)
            return _publishingNativePlacement > 0 && command.PlayerId == 1
                ? null : ValidatePlacement(BuildPlacementIntent.FromJson(command.JsonPayload), command.PlayerId != 1);
        if (command.CommandType == BuildPlacementBatchIntent.CommandType)
        {
            return ValidateBuildBatch(command);
        }
        return "This action cannot be shared.";
    }

    private string? ValidatePlacement(BuildPlacementIntent placement, bool checkTiles, bool requireDraggable = false)
    {
        try
        {
            var error = PreparePlacementValidation(placement, requireDraggable, out var validation);
            return error != null || !checkTiles ? error : ValidatePlacementTiles(placement, validation, out _);
        }
        catch (Exception ex)
        {
            return $"Host could not validate building key {placement.Key}: {Unwrap(ex).Message}";
        }
    }

    private string? PreparePlacementValidation(BuildPlacementIntent placement, bool requireDraggable,
        out PlacementValidation validation)
    {
        validation = null!;
        if (!_installed || _placementDefinition == null)
            return "Outlanders build-placement hook is not installed on the host.";
        var world = OutlandersGameApi.Singleton(_worldType!);
        if (world == null) return "Outlanders world is not initialized.";
        var key = _placementCodec!.CreatePrefabKey(placement);
        var definition = _placementDefinition.Invoke(world, new[] { key });
        if (definition == null) return $"Building key {placement.Key} is not available in the host world.";
        var type = definition.GetType();
        var buildable = type.GetProperty("Buildable", BindingFlags.Instance | BindingFlags.Public)?.GetValue(definition);
        if (buildable is not bool allowed) return $"Building key {placement.Key} buildability could not be verified.";
        if (!allowed) return $"Building key {placement.Key} is not currently buildable.";
        if (requireDraggable && type.GetProperty("Draggable", OutlandersGameApi.Instance)?.GetValue(definition) is not true)
            return "This blueprint cannot be dragged.";
        validation = new PlacementValidation(world, definition);
        return null;
    }

    private string? ValidatePlacementTiles(BuildPlacementIntent placement, PlacementValidation validation,
        out PlacementFootprint footprint)
    {
        footprint = default;
        if (_placementRules == null) return "The host cannot validate building locations in this game build.";
        if (!_placementRules.IsInsideWorld(validation.World, placement.PositionX, placement.PositionY))
            return OutsideWorld;
        if (!validation.DimensionsVerified)
        {
            var dimensions = validation.Definition.GetType().GetProperty("Dimensions", OutlandersGameApi.Instance)
                ?.GetValue(validation.Definition) ?? throw new InvalidOperationException("The placement dimensions are unavailable.");
            if (!MatchesDimensions(dimensions, placement))
                return "The requested footprint differs from the host's building definition.";
            validation.DimensionsVerified = true;
        }
        if (!PlacementFootprint.TryCreate(placement, out footprint))
            return "The requested position or rotation does not fit the building grid.";
        if (!_placementRules.IsInsideWorld(validation.World, footprint))
            return FootprintOutsideWorld;
        if (_placementRules.IsOccupied(footprint)) return Occupied;
        validation.Terrain ??= _placementRules.PrepareTerrainCheck(validation.World, validation.Definition);
        return _placementRules.IsTerrainAllowed(validation.Terrain.Value, footprint) ? null : PlacementRules.BlockedTerrain;
    }

    private sealed class PlacementValidation
    {
        internal readonly object World;
        internal readonly object Definition;
        internal bool DimensionsVerified;
        internal PlacementRules.TerrainCheck? Terrain;

        internal PlacementValidation(object world, object definition)
        {
            World = world;
            Definition = definition;
        }
    }

    private static bool MatchesDimensions(object dimensions, BuildPlacementIntent placement)
    {
        var type = dimensions.GetType();
        var x = (int)type.GetField("x")!.GetValue(dimensions)!;
        var y = (int)type.GetField("y")!.GetValue(dimensions)!;
        return x > 0 && y > 0 && placement.SizeX == x && placement.SizeY == y;
    }

    private string? ApplyAcceptedCommand(CommandEnvelope command)
    {
        try
        {
            if (command.CommandType == SimulationClockState.SpeedCommandType)
                return ApplySpeedIntent(command);
            if (command.CommandType == WorkerSlotIntent.CommandType)
                return ApplyWorkerIntent(command);
            if (command.CommandType == SitePriorityIntent.CommandType)
                return ApplyPriorityIntent(command);
            if (command.CommandType == RecycleIntent.CommandType)
                return ApplyRecycleIntent(command);
            var placements = command.CommandType switch
            {
                BuildPlacementIntent.CommandType => new[] { BuildPlacementIntent.FromJson(command.JsonPayload) },
                BuildPlacementBatchIntent.CommandType => BuildPlacementBatchIntent.FromJson(command.JsonPayload).Placements,
                _ => null
            };
            if (placements == null) return "This action cannot be shared.";
            ResetConstructionStateIfNeeded();
            var fromDrag = command.CommandType == BuildPlacementBatchIntent.CommandType;
            if (_publishingNativePlacement > 0 && command.PlayerId == 1)
            {
                foreach (var placement in placements)
                    TryRecordPlacement(placement, command);
                return null;
            }
            var instance = (_sitePlacementType == null ? null : OutlandersGameApi.Singleton(_sitePlacementType))
                ?? throw new InvalidOperationException("SitePlacementSystem is not initialized.");

            var isHost = _controller.IsHost;
            var applied = isHost ? new List<BuildPlacementIntent>(placements.Length) : null;
            string? failure = null;
            _applyingAcceptedCommand++;
            try
            {
                foreach (var placement in placements)
                {
                    var address = BuildingAddress.From(placement);
                    try
                    {
                        if (!isHost && IsStalePlacement(address, command.CommandId)) continue;
                        if (!isHost && _construction != null)
                        {
                            if (_guestRemovals.ContainsKey(address) || _construction.Read(address) != null)
                            {
                                var existingSiteError = TryRecordPlacement(placement, command);
                                failure ??= existingSiteError;
                                continue;
                            }
                            if (!CanReplayPlacement(placement))
                            {
                                TryRecordPlacement(placement, command);
                                failure ??= $"Shared blueprint {placement.Key} could not fit the local map at ({address.X}, {address.Y}).";
                                continue;
                            }
                        }
                        PlaceSharedSite(instance, placement);
                        if (_construction != null && !WasSiteCreated(address))
                            throw new InvalidOperationException("Outlanders did not create the requested construction.");
                    }
                    catch (Exception ex)
                    {
                        var error = $"Shared blueprint {placement.Key} could not be placed at ({address.X}, {address.Y}). {Unwrap(ex).Message}";
                        _log(error);
                        failure ??= error;
                        if (!isHost || !WasSiteCreated(address)) continue;
                    }
                    applied?.Add(placement);
                    var trackingError = TryRecordPlacement(placement, command);
                    if (!isHost) failure ??= trackingError;
                }
            }
            finally
            {
                _applyingAcceptedCommand--;
            }

            if (applied != null)
            {
                if (applied.Count == 0) return failure ?? "The host could not place the requested buildings.";
                if (fromDrag && applied.Count != placements.Length)
                {
                    command.JsonPayload = new BuildPlacementBatchIntent { Placements = applied.ToArray() }.ToJson();
                    _log($"Applied {applied.Count} of {placements.Length} requested placements for blueprint {placements[0].Key}.");
                }
            }
            else if (failure != null) return failure;
            _log($"Applied accepted build command {command.CommandId}: {applied?.Count ?? placements.Length} placement(s) for blueprint {placements[0].Key}.");
            return null;
        }
        catch (Exception ex)
        {
            var message = $"Accepted build command {command.CommandId} could not be applied: {Unwrap(ex).Message}";
            _log(message);
            return message;
        }
    }

    private bool WasSiteCreated(BuildingAddress address)
    {
        // The game can throw after it has already added a construction to the map.
        try { return _construction?.Read(address) != null; }
        catch (Exception ex)
        {
            _log($"Could not check whether the native placement succeeded. {Unwrap(ex).Message}");
            return false;
        }
    }

    private string? TryRecordPlacement(BuildPlacementIntent placement, CommandEnvelope command)
    {
        try
        {
            RecordPlacement(placement, command.PlayerId, command.CommandId);
            return null;
        }
        catch (Exception ex)
        {
            var error = $"Could not track shared blueprint {placement.Key}. {Unwrap(ex).Message}";
            _log(error);
            return error;
        }
    }

    private bool CanReplayPlacement(BuildPlacementIntent placement)
    {
        var world = _worldType == null ? null : OutlandersGameApi.Singleton(_worldType);
        return world != null && _placementRules != null && PlacementFootprint.TryCreate(placement, out var footprint) &&
            _placementRules.IsInsideWorld(world, footprint) && !_placementRules.IsOccupied(footprint);
    }

    private bool SendGameIntent(string type, string payload)
    {
        _lastIntentTick = Math.Max(_lastIntentTick, ReadSimulationTick());
        return _controller.SendPlayerIntent(new CommandEnvelope
        {
            SimulationTick = _lastIntentTick,
            CommandType = type,
            JsonPayload = payload
        });
    }

    private long ReadSimulationTick()
    {
        try
        {
            var worldType = _worldType!;
            var world = OutlandersGameApi.Singleton(worldType);
            var clock = worldType.GetProperty("Clock", BindingFlags.Instance | BindingFlags.Public)?.GetValue(world!);
            var timePassed = clock?.GetType().GetField("TimePassed", BindingFlags.Instance | BindingFlags.Public)?.GetValue(clock);
            return Convert.ToInt64(Math.Round(Convert.ToDouble(timePassed) * 1000));
        }
        catch
        {
            return 0;
        }
    }

    private void RunDiagnosticScan()
    {
        var gameAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name == "Assembly-CSharp");
        var candidates = gameAssembly?.GetTypes()
            .Where(type => type.Name.Contains("Placement", StringComparison.OrdinalIgnoreCase))
            .Select(type => type.FullName)
            .Take(20)
            .ToArray() ?? Array.Empty<string>();
        _log($"Optional placement diagnostics: {string.Join(", ", candidates)}");
    }

    private static Exception Unwrap(Exception exception)
    {
        return exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
    }
}
