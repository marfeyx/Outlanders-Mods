using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed class GameHookBridge : IDisposable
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
    private ReflectionBuildPlacementCodec? _placementCodec;
    private int _frames;
    private bool _installed;
    private bool _diagnosticsRun;
    private bool _reportedInstallFailure;
    private long _lastIntentTick;

    [ThreadStatic]
    private static int _applyingAcceptedCommand;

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
            PatchPrefix(_placeOneSite, nameof(PlaceOneSitePrefix));
            var multiPlace = _sitePlacementType.GetMethods(OutlandersGameApi.Instance)
                .SingleOrDefault(method => method.Name == "PlaceMultipleSites" && method.GetParameters().Length == 1);
            if (multiPlace != null) PatchPrefix(multiPlace, nameof(PlaceMultipleSitesPrefix));
            _installed = true;
            _log("Installed gameplay hook: SitePlacementSystem.PlaceOneSite(SiteSpawn).");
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

    private static bool PlaceOneSitePrefix(object[] __args)
    {
        var bridge = _active;
        if (bridge == null || _applyingAcceptedCommand > 0 || __args.Length != 1)
        {
            return true;
        }

        return bridge.CaptureLocalPlacement(__args[0]);
    }

    private static bool PlaceMultipleSitesPrefix()
    {
        var bridge = _active;
        if (bridge == null || !bridge._controller.IsWorldGuest) return true;
        bridge._controller.State.SetNotice("Place buildings individually when visiting a world.");
        return false;
    }

    private bool CaptureLocalPlacement(object spawn)
    {
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;
        try
        {
            var placement = _placementCodec!.Capture(spawn);
            _lastIntentTick = Math.Max(_lastIntentTick, ReadSimulationTick());
            var command = new CommandEnvelope
            {
                SimulationTick = _lastIntentTick,
                CommandType = BuildPlacementIntent.CommandType,
                JsonPayload = placement.ToJson()
            };
            var sent = _controller.SendPlayerIntent(command);
            if (sent)
            {
                _log($"Captured build placement {placement.Key} at ({placement.PositionX}, {placement.PositionY}).");
            }
            else
            {
                _controller.State.SetError("Build placement was not accepted by the multiplayer session.");
            }

            return false;
        }
        catch (Exception ex)
        {
            var message = $"Build placement capture failed; local placement was suppressed: {Unwrap(ex).Message}";
            _controller.State.SetError(message);
            _log(message);
            return false;
        }
    }

    private string? ValidateIntent(CommandEnvelope command)
    {
        if (command.CommandType != BuildPlacementIntent.CommandType) return "This action cannot be shared.";
        BuildPlacementIntent placement;
        try
        {
            placement = BuildPlacementIntent.FromJson(command.JsonPayload);
        }
        catch (Exception ex)
        {
            return $"Build placement payload is invalid: {Unwrap(ex).Message}";
        }

        if (!_installed || _prefabKeyType == null)
        {
            return "Outlanders build-placement hook is not installed on the host.";
        }

        try
        {
            var worldType = _worldType!;
            var world = OutlandersGameApi.Singleton(worldType);
            if (world == null) return "Outlanders world is not initialized.";
            var key = _placementCodec!.CreatePrefabKey(placement);
            var definitionMethod = worldType.GetMethod(
                "PlaceableDefinitionFor",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: new[] { _prefabKeyType },
                modifiers: null);
            var definition = definitionMethod?.Invoke(world, new[] { key });
            if (definition == null) return $"Building key {placement.Key} is not available in the host world.";
            var buildable = definition.GetType().GetProperty("Buildable", BindingFlags.Instance | BindingFlags.Public)?.GetValue(definition);
            if (buildable is not bool allowed) return $"Building key {placement.Key} buildability could not be verified.";
            if (!allowed) return $"Building key {placement.Key} is not currently buildable.";
            if (command.PlayerId != 1)
            {
                var bounds = worldType.GetProperty("worldBounds", OutlandersGameApi.Instance)?.GetValue(world)
                    ?? throw new InvalidOperationException("The host map bounds are unavailable.");
                var within = OutlandersGameApi.RequireMethod(bounds.GetType(), "WithinBounds",
                    OutlandersGameApi.Instance, _float2Type!);
                var center = _placementCodec.CreateFloat2(placement.PositionX, placement.PositionY);
                if (within.Invoke(bounds, new[] { center }) is not true) return "That location is outside the host world.";
                var dimensions = definition.GetType().GetProperty("Dimensions", OutlandersGameApi.Instance)?.GetValue(definition)
                    ?? throw new InvalidOperationException("The placement dimensions are unavailable.");
                if (!MatchesDimensions(dimensions, placement, out var width, out var height))
                    return "The requested footprint differs from the host's building definition.";
                if (width * height > 1024) return "The requested footprint is too large.";
                var halfWidth = (width - 1) * 0.5f;
                var halfHeight = (height - 1) * 0.5f;
                var min = _placementCodec.CreateFloat2(placement.PositionX - halfWidth, placement.PositionY - halfHeight);
                var max = _placementCodec.CreateFloat2(placement.PositionX + halfWidth, placement.PositionY + halfHeight);
                if (within.Invoke(bounds, new[] { min }) is not true || within.Invoke(bounds, new[] { max }) is not true)
                    return "The building extends beyond the host world.";
                if (HasObstructedTiles(placement, width, height))
                    return "That location is occupied in the host world.";
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"Host could not validate building key {placement.Key}: {Unwrap(ex).Message}";
        }
    }

    private static bool MatchesDimensions(object dimensions, BuildPlacementIntent placement, out int width, out int height)
    {
        var type = dimensions.GetType();
        var x = (int)type.GetField("x")!.GetValue(dimensions)!;
        var y = (int)type.GetField("y")!.GetValue(dimensions)!;
        const float tolerance = 0.01f;
        width = (int)Math.Round(placement.SizeX);
        height = (int)Math.Round(placement.SizeY);
        return x > 0 && y > 0 &&
            Math.Abs(width - placement.SizeX) <= tolerance && Math.Abs(height - placement.SizeY) <= tolerance &&
            ((width == x && height == y) || (width == y && height == x));
    }

    private bool HasObstructedTiles(BuildPlacementIntent placement, int width, int height)
    {
        var maps = OutlandersGameApi.RequireType(_worldType!.Assembly, "Maps");
        var getConstruction = OutlandersGameApi.RequireMethod(maps, "GetConstruction", OutlandersGameApi.Static, _float2Type!);
        var keyField = getConstruction.ReturnType.GetField("Key")!;
        var categoryField = keyField.FieldType.GetField("Category")!;
        var startX = placement.PositionX - (width - 1) * 0.5f;
        var startY = placement.PositionY - (height - 1) * 0.5f;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var point = _placementCodec!.CreateFloat2(startX + x, startY + y);
            var construction = getConstruction.Invoke(null, new[] { point })!;
            var category = Convert.ToInt32(categoryField.GetValue(keyField.GetValue(construction)));
            if (category is 3 or 4 or 9 or 10) return true;
        }
        return false;
    }

    private string? ApplyAcceptedCommand(CommandEnvelope command)
    {
        if (command.CommandType != BuildPlacementIntent.CommandType) return "This action cannot be shared.";
        try
        {
            var placement = BuildPlacementIntent.FromJson(command.JsonPayload);
            var instance = (_sitePlacementType == null ? null : OutlandersGameApi.Singleton(_sitePlacementType))
                ?? throw new InvalidOperationException("SitePlacementSystem is not initialized.");
            var spawn = _placementCodec!.CreateSpawn(placement);

            _applyingAcceptedCommand++;
            try
            {
                _placeOneSite!.Invoke(instance, new[] { spawn });
            }
            finally
            {
                _applyingAcceptedCommand--;
            }

            _log($"Applied accepted build command {command.CommandId}: building {placement.Key} at ({placement.PositionX}, {placement.PositionY}).");
            return null;
        }
        catch (Exception ex)
        {
            var message = $"Accepted build command {command.CommandId} could not be applied: {Unwrap(ex).Message}";
            _log(message);
            return message;
        }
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
