using System;
using System.Linq;
using System.Reflection;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

internal sealed class CursorGameView
{
    private static readonly object[] LeftMouseButton = { 0 };
    private readonly Type _worldType;
    private readonly Type _cameraControlsType;
    private readonly PropertyInfo _camera;
    private readonly PropertyInfo _mousePosition;
    private readonly PropertyInfo _applicationFocused;
    private readonly PropertyInfo? _eventSystem;
    private readonly MethodInfo? _pointerOverUi;
    private readonly MethodInfo _mouseButtonDown;
    private readonly MethodInfo _screenToRay;
    private readonly MethodInfo _pointFromRay;
    private readonly MethodInfo _worldToScreen;
    private readonly ConstructorInfo _vector;
    private readonly FieldInfo _x;
    private readonly FieldInfo _y;
    private readonly FieldInfo _z;
    private readonly PropertyInfo _width;
    private readonly PropertyInfo _height;

    internal CursorGameView(Assembly game)
    {
        _worldType = OutlandersGameApi.RequireType(game, "WorldBehaviour");
        _cameraControlsType = OutlandersGameApi.RequireType(game, "CameraControls");
        _camera = OutlandersGameApi.RequireProperty(_cameraControlsType, "Camera", OutlandersGameApi.Instance);

        var input = ResolveUnityType("UnityEngine.Input", "UnityEngine.InputLegacyModule");
        _mousePosition = OutlandersGameApi.RequireProperty(input, "mousePosition", OutlandersGameApi.Static);
        _mouseButtonDown = OutlandersGameApi.RequireMethod(input, "GetMouseButtonDown", OutlandersGameApi.Static, typeof(int));
        var app = ResolveUnityType("UnityEngine.Application", "UnityEngine.CoreModule");
        _applicationFocused = OutlandersGameApi.RequireProperty(app, "isFocused", OutlandersGameApi.Static);
        var screen = ResolveUnityType("UnityEngine.Screen", "UnityEngine.CoreModule");
        _width = OutlandersGameApi.RequireProperty(screen, "width", OutlandersGameApi.Static);
        _height = OutlandersGameApi.RequireProperty(screen, "height", OutlandersGameApi.Static);

        var eventSystem = Type.GetType("UnityEngine.EventSystems.EventSystem, UnityEngine.UI");
        _eventSystem = eventSystem?.GetProperty("current", OutlandersGameApi.Static);
        _pointerOverUi = eventSystem?.GetMethod("IsPointerOverGameObject", Type.EmptyTypes);

        var vector = _mousePosition.PropertyType;
        _vector = vector.GetConstructor(new[] { typeof(float), typeof(float), typeof(float) })
            ?? throw new MissingMethodException(vector.FullName, ".ctor");
        _x = vector.GetField("x") ?? throw new MissingFieldException(vector.FullName, "x");
        _y = vector.GetField("y") ?? throw new MissingFieldException(vector.FullName, "y");
        _z = vector.GetField("z") ?? throw new MissingFieldException(vector.FullName, "z");
        var cameraType = _camera.PropertyType;
        _screenToRay = OutlandersGameApi.RequireMethod(cameraType, "ScreenPointToRay", OutlandersGameApi.Instance, vector);
        _worldToScreen = OutlandersGameApi.RequireMethod(cameraType, "WorldToScreenPoint", OutlandersGameApi.Instance, vector);
        _pointFromRay = OutlandersGameApi.RequireMethod(_worldType, "GetPointFromRay", OutlandersGameApi.Instance, _screenToRay.ReturnType);
    }

    internal int Width => (int)_width.GetValue(null)!;
    internal int Height => (int)_height.GetValue(null)!;

    internal bool GroundClick() => _mouseButtonDown.Invoke(null, LeftMouseButton) is true &&
        (_eventSystem?.GetValue(null) is not { } system || _pointerOverUi?.Invoke(system, null) is not true);

    internal bool TryReadPosition(uint click, out CursorPresence position)
    {
        position = new CursorPresence(false, 0, 0, 0, click);
        if (_applicationFocused.GetValue(null) is not true) return false;
        var camera = ReadCamera();
        var world = OutlandersGameApi.Singleton(_worldType);
        var mouse = _mousePosition.GetValue(null);
        if (camera == null || world == null || mouse == null) return false;

        var screenX = (float)_x.GetValue(mouse)!;
        var screenY = (float)_y.GetValue(mouse)!;
        if (!InsideScreen(screenX, screenY, Width, Height)) return false;

        var ray = _screenToRay.Invoke(camera, new[] { mouse });
        var point = _pointFromRay.Invoke(world, new[] { ray });
        if (point == null) return false;
        var sample = new CursorPresence(true, (float)_x.GetValue(point)!,
            (float)_y.GetValue(point)!, (float)_z.GetValue(point)!, click);
        if (!sample.IsValid) return false;
        position = sample;
        return true;
    }

    internal bool TryProject(CursorPresence point, out float x, out float y, out int width, out int height, bool keepOnScreen = false)
    {
        x = y = 0;
        width = Width;
        height = Height;
        var camera = ReadCamera();
        if (camera == null) return false;
        var vector = _vector.Invoke(new object[] { point.X, point.Y, point.Z });
        var screen = _worldToScreen.Invoke(camera, new[] { vector });
        if (screen == null) return false;
        x = (float)_x.GetValue(screen)!;
        y = height - (float)_y.GetValue(screen)!;
        var inFront = (float)_z.GetValue(screen)! > 0;
        if (inFront && InsideScreen(x, y, width, height)) return true;
        if (!keepOnScreen || !float.IsFinite(x) || !float.IsFinite(y) || width <= 26 || height <= 26) return false;
        var dx = (x - width * 0.5f) * (inFront ? 1 : -1);
        var dy = (y - height * 0.5f) * (inFront ? 1 : -1);
        if (dx == 0 && dy == 0) dy = 1;
        var scale = Math.Max(Math.Abs(dx) / (width * 0.5f - 13), Math.Abs(dy) / (height * 0.5f - 13));
        x = width * 0.5f + dx / scale;
        y = height * 0.5f + dy / scale;
        return true;
    }

    private object? ReadCamera()
    {
        var controls = OutlandersGameApi.Singleton(_cameraControlsType);
        return controls == null ? null : _camera.GetValue(controls);
    }

    private static bool InsideScreen(float x, float y, int width, int height) =>
        x >= 0 && x < width && y >= 0 && y < height;

    private static Type ResolveUnityType(string name, string module) =>
        Type.GetType($"{name}, {module}") ??
        AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null) ??
        throw new TypeLoadException(name);
}
