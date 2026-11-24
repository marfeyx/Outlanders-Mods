using System;
using System.Linq;
using System.Reflection;

namespace OutlandersMultiplayer.Mod.Overlay;

internal readonly record struct GuiRect(float X, float Y, float W, float H);
internal readonly record struct GuiTint(float R, float G, float B, float A = 1);

internal sealed class ReflectionGui
{
    private readonly Type _gui = Resolve("UnityEngine.GUI");
    private readonly Type _style = Resolve("UnityEngine.GUIStyle");
    private readonly Type _event = Resolve("UnityEngine.Event");
    private readonly Type _rect = Resolve("UnityEngine.Rect");
    private readonly Type _color = Resolve("UnityEngine.Color");
    private readonly Type _utility = Resolve("UnityEngine.GUIUtility");
    private readonly Type _screen = Resolve("UnityEngine.Screen");
    private readonly Type _content = Resolve("UnityEngine.GUIContent");
    private MethodInfo? _box;
    private MethodInfo? _button;
    private MethodInfo? _label;
    private object? _emptyContent;
    private object? _emptyStyle;
    private object? _boxStyle;
    private bool _textFocused;

    public int Width => (int)Get(_screen, null, "width")!;
    public string Clipboard
    {
        get => (string?)Get(_utility, null, "systemCopyBuffer") ?? string.Empty;
        set => Set(_utility, null, "systemCopyBuffer", value);
    }

    public void Initialize()
    {
        if (_emptyContent != null) return;
        _box = _gui.GetMethod("Box", new[] { _rect, _content, _style })!;
        _button = _gui.GetMethod("Button", new[] { _rect, _content, _style })!;
        _label = _gui.GetMethod("Label", new[] { _rect, typeof(string), _style })!;
        _emptyStyle = Get(_style, null, "none");
        _boxStyle = Activator.CreateInstance(_style)!;
        var textureType = Resolve("UnityEngine.Texture2D");
        var background = Get(textureType, null, "whiteTexture");
        var normal = Get(_style, _boxStyle, "normal")!;
        Set(normal.GetType(), normal, "background", background);
        _emptyContent = Activator.CreateInstance(_content, string.Empty);
    }

    public object Style(string skinStyle, int size, GuiTint text, bool bold = false, bool wrap = false, bool center = false)
    {
        var style = Activator.CreateInstance(_style, SkinStyle(skinStyle))!;
        Set(_style, style, "fontSize", size);
        Set(_style, style, "wordWrap", wrap);
        SetEnum(style, "fontStyle", bold ? "Bold" : "Normal");
        SetEnum(style, "alignment", center ? "MiddleCenter" : "MiddleLeft");

        foreach (var stateName in new[] { "normal", "hover", "active", "focused" })
        {
            var state = Get(_style, style, stateName)!;
            Set(state.GetType(), state, "textColor", Color(text));
        }

        return style;
    }

    public void Fill(GuiRect rect, GuiTint tint)
    {
        var original = Get(_gui, null, "backgroundColor");
        Set(_gui, null, "backgroundColor", Color(tint));
        try
        {
            _box!.Invoke(null, new[] { Rect(rect), _emptyContent, _boxStyle });
        }
        finally
        {
            Set(_gui, null, "backgroundColor", original);
        }
    }

    public bool Button(GuiRect rect) =>
        (bool)_button!.Invoke(null, new[] { Rect(rect), _emptyContent, _emptyStyle })!;

    public void Label(GuiRect rect, string text, object style) =>
        _label!.Invoke(null, new[] { Rect(rect), text, style });

    public string EditCode(GuiRect rect, string text, object style, object hint)
    {
        var current = Get(_event, null, "current");
        if (current != null)
        {
            var type = Get(_event, current, "type")?.ToString();
            if (type == "MouseDown")
            {
                _textFocused = IsHovered(rect);
                _replaceCode = false;
            }
            var paste = Get(_event, current, "commandName") as string == "Paste";
            if (_textFocused && paste && (type is "ValidateCommand" or "ExecuteCommand"))
            {
                if (type == "ExecuteCommand")
                {
                    text = Clipboard.Trim();
                    _replaceCode = false;
                }
                Use(current);
            }
            else if (_textFocused && type == "KeyDown")
            {
                var key = Get(_event, current, "keyCode")?.ToString();
                var control = Get(_event, current, "control") is true;
                if (key == "V" && control)
                {
                    text = Clipboard.Trim();
                    _replaceCode = false;
                    Use(current);
                }
                else if (key == "A" && control)
                {
                    _replaceCode = true;
                    Use(current);
                }
                else if (key == "Backspace" || key == "Delete")
                {
                    text = _replaceCode || key == "Delete" || text.Length == 0 ? string.Empty : text[..^1];
                    _replaceCode = false;
                    Use(current);
                }
                else if (Get(_event, current, "character") is char character
                    && (char.IsLetterOrDigit(character) || character == '-'))
                {
                    if (_replaceCode) text = string.Empty;
                    text += character;
                    _replaceCode = false;
                    Use(current);
                }
            }
        }

        if (text.Length > 64) text = text[..64];
        var marker = _textFocused && DateTime.UtcNow.Millisecond < 500 ? "|" : string.Empty;
        Label(new GuiRect(rect.X + 8, rect.Y, rect.W - 16, rect.H),
            text.Length > 0 || _textFocused ? text + marker : "Paste or type a code",
            text.Length > 0 || _textFocused ? style : hint);
        return text;
    }

    private bool _replaceCode;

    public void ClearFocus()
    {
        _textFocused = false;
        _replaceCode = false;
    }

    private object? SkinStyle(string name)
    {
        var skin = Get(_gui, null, "skin")!;
        return Get(skin.GetType(), skin, name);
    }

    private void Use(object current) => _event.GetMethod("Use")!.Invoke(current, null);

    public bool IsHovered(GuiRect rect)
    {
        var current = Get(_event, null, "current");
        if (current == null) return false;
        var mouse = Get(_event, current, "mousePosition")!;
        return (bool)_rect.GetMethod("Contains", new[] { mouse.GetType() })!.Invoke(Rect(rect), new[] { mouse })!;
    }

    public bool KeyDown(string key, bool requireTextFocus = false)
    {
        var current = Get(_event, null, "current");
        if (current == null || Get(_event, current, "type")?.ToString() != "KeyDown"
            || Get(_event, current, "keyCode")?.ToString() != key
            || (requireTextFocus && !_textFocused))
        {
            return false;
        }

        _event.GetMethod("Use")!.Invoke(current, null);
        return true;
    }

    public void ConsumePointer(GuiRect rect)
    {
        var current = Get(_event, null, "current");
        if (current == null || !IsHovered(rect)) return;
        var kind = Get(_event, current, "type")?.ToString();
        if (kind is "MouseDown" or "MouseUp" or "MouseDrag" or "ScrollWheel")
            _event.GetMethod("Use")!.Invoke(current, null);
    }

    private object Rect(GuiRect r) => Activator.CreateInstance(_rect, r.X, r.Y, r.W, r.H)!;
    private object Color(GuiTint c) => Activator.CreateInstance(_color, c.R, c.G, c.B, c.A)!;

    private void SetEnum(object style, string propertyName, string name)
    {
        var property = _style.GetProperty(propertyName)!;
        property.SetValue(style, Enum.Parse(property.PropertyType, name));
    }

    private static object? Get(Type type, object? target, string name) =>
        type.GetProperty(name)?.GetValue(target);

    private static void Set(Type type, object? target, string name, object? value) =>
        type.GetProperty(name)!.SetValue(target, value);

    private static Type Resolve(string name) =>
        Type.GetType($"{name}, UnityEngine.CoreModule")
        ?? Type.GetType($"{name}, UnityEngine.IMGUIModule")
        ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null)
        ?? throw new TypeLoadException(name);
}