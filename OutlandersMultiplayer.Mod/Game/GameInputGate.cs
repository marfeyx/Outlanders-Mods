using System;
using System.Reflection;
using HarmonyLib;
using OutlandersMultiplayer.Mod.Overlay;

namespace OutlandersMultiplayer.Mod.Game;

internal sealed class GameInputGate : IDisposable
{
    private static GameInputGate? _active;
    private readonly HarmonyLib.Harmony _harmony = new("marfeyx.outlanders-multiplayer.overlay");
    private readonly Func<GuiRect?> _getPanelBounds;
    private readonly Action<string> _log;
    private PropertyInfo? _mousePosition;
    private PropertyInfo? _screenHeight;
    private FieldInfo? _mouseX;
    private FieldInfo? _mouseY;
    private PropertyInfo? _raycastPosition;
    private FieldInfo? _raycastX;
    private FieldInfo? _raycastY;
    private MethodInfo? _clearRaycasts;
    private bool _inputError;

    internal GameInputGate(Func<GuiRect?> getPanelBounds, Action<string> log)
    {
        _getPanelBounds = getPanelBounds;
        _log = log;
    }

    internal bool PointerOverPanel => IsPointerOverPanel();

    internal void Install()
    {
        _active = this;
        if (OutlandersGameApi.GameAssembly is { } game)
        {
            var input = OutlandersGameApi.FindType(game, "InputController");
            Patch(input?.GetMethod("PointerCanTap", OutlandersGameApi.Static), nameof(AllowPointerGesture));
            Patch(input?.GetMethod("PointerCanDrag", OutlandersGameApi.Static), nameof(AllowPointerGesture));

            var world = OutlandersGameApi.FindType(game, "WorldBehaviour");
            Patch(world?.GetMethod("Tap", OutlandersGameApi.Instance), nameof(AllowWorldPointer));
            Patch(world?.GetMethod("DragBegan", OutlandersGameApi.Instance), nameof(AllowWorldPointer));
        }

        var eventSystem = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
        var raycast = eventSystem?.GetMethod("RaycastAll", OutlandersGameApi.Instance);
        if (raycast == null) return;
        var parameters = raycast.GetParameters();
        _clearRaycasts = parameters[1].ParameterType.GetMethod("Clear", Type.EmptyTypes);
        _raycastPosition = parameters[0].ParameterType.GetProperty("position");
        _raycastX = _raycastPosition?.PropertyType.GetField("x");
        _raycastY = _raycastPosition?.PropertyType.GetField("y");
        if (_clearRaycasts != null && _raycastX != null && _raycastY != null)
            Patch(raycast, nameof(AllowGameRaycast));
    }

    private bool IsPointerOverPanel(object? raycastEvent = null)
    {
        if (_inputError) return false;
        try
        {
            if (_getPanelBounds() is not { } bounds) return false;
            if (_mousePosition == null) BindPointer();
            var pointer = raycastEvent == null ? _mousePosition!.GetValue(null) : _raycastPosition!.GetValue(raycastEvent);
            if (pointer == null) return false;
            var xField = raycastEvent == null ? _mouseX : _raycastX;
            var yField = raycastEvent == null ? _mouseY : _raycastY;
            var x = (float)xField!.GetValue(pointer)!;
            var y = (int)_screenHeight!.GetValue(null)! - (float)yField!.GetValue(pointer)!;
            return bounds.Contains(x, y);
        }
        catch (Exception error)
        {
            _inputError = true;
            _log("Could not detect the pointer over the multiplayer panel. " + OutlandersGameApi.ErrorMessage(error));
            return false;
        }
    }

    public void Dispose()
    {
        if (_active == this) _active = null;
        _harmony.UnpatchSelf();
    }

    private void BindPointer()
    {
        var input = Type.GetType("UnityEngine.Input, UnityEngine.InputLegacyModule")
            ?? throw new TypeLoadException("UnityEngine.Input");
        var screen = Type.GetType("UnityEngine.Screen, UnityEngine.CoreModule")
            ?? throw new TypeLoadException("UnityEngine.Screen");
        _mousePosition = OutlandersGameApi.RequireProperty(input, "mousePosition", OutlandersGameApi.Static);
        _screenHeight = OutlandersGameApi.RequireProperty(screen, "height", OutlandersGameApi.Static);
        _mouseX = _mousePosition.PropertyType.GetField("x") ?? throw new MissingFieldException("Vector3", "x");
        _mouseY = _mousePosition.PropertyType.GetField("y") ?? throw new MissingFieldException("Vector3", "y");
    }

    private void Patch(MethodInfo? method, string prefixName)
    {
        if (method == null) return;
        var prefix = new HarmonyMethod(typeof(GameInputGate).GetMethod(prefixName, OutlandersGameApi.Static)!);
        try
        {
            _harmony.Patch(method, prefix: prefix);
        }
        catch (Exception error)
        {
            _log("Could not protect multiplayer panel pointer actions. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private static bool AllowPointerGesture(ref bool __result)
    {
        if (_active?.PointerOverPanel != true) return true;
        __result = false;
        return false;
    }

    private static bool AllowWorldPointer() => _active?.PointerOverPanel != true;

    private static bool AllowGameRaycast(object __0, object __1)
    {
        var gate = _active;
        if (gate?.IsPointerOverPanel(__0) != true) return true;
        gate._clearRaycasts!.Invoke(__1, null);
        return false;
    }
}
