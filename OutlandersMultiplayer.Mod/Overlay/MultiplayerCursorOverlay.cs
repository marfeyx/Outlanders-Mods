using System;
using System.Diagnostics;
using OutlandersMultiplayer.Core.Protocol;
using OutlandersMultiplayer.Mod.Game;

namespace OutlandersMultiplayer.Mod.Overlay;

internal sealed class MultiplayerCursorOverlay
{
    private const double SampleInterval = 1.0 / 15;
    private const double KeepAliveInterval = 0.3;
    private const double RemoteTimeout = 4 * KeepAliveInterval;
    private const double ClickDuration = 0.45;
    private static readonly GuiTint Cyan = new(0.43f, 0.96f, 0.91f);
    private static readonly GuiTint Shadow = new(0.05f, 0.11f, 0.14f, 0.92f);
    private readonly MultiplayerController _controller;
    private readonly GameHookBridge _hooks;
    private readonly Action<string> _log;
    private CursorGameView? _view;
    private ReflectionGui? _gui;
    private object? _labelStyle;
    private string? _builder;
    private CursorPresence _hovered;
    private bool _disabled;
    private uint _click;
    private CursorPresence? _pendingClick;
    private CursorPresence _sent;
    private long _lastSample;
    private long _lastSend;
    private long _lastReceived;
    private CursorPresence _from;
    private CursorPresence _to;

    internal MultiplayerCursorOverlay(MultiplayerController controller, GameHookBridge hooks, Action<string> log)
    {
        _controller = controller;
        _hooks = hooks;
        _log = log;
    }

    internal void Update(bool pointerOverPanel)
    {
        if (_disabled) return;
        if (_controller.ActiveWorldIdentity == null)
        {
            _lastSample = _lastSend = _lastReceived = 0;
            _pendingClick = null;
            _sent = _hovered = default;
            _builder = null;
            return;
        }

        try
        {
            if (_view == null && OutlandersGameApi.GameAssembly is { } game)
                _view = new CursorGameView(game);
            if (_view == null) return;

            if (pointerOverPanel)
            {
                _pendingClick = null;
                _builder = null;
            }
            else if (_controller.HasCursorPeer && _view.GroundClick() &&
                _view.TryReadPosition(unchecked(_click + 1), out var clicked))
            {
                _click = clicked.Click;
                _pendingClick = clicked;
            }
            var now = Stopwatch.GetTimestamp();
            if (Elapsed(_lastSample, now) < SampleInterval) return;
            _lastSample = now;
            var cursor = new CursorPresence(false, 0, 0, 0, _click);
            if (!pointerOverPanel && _view.TryReadPosition(_click, out cursor) && _pendingClick is { } click)
                cursor = click;
            _pendingClick = null;

            _hovered = cursor;
            _builder = cursor.Visible ? _hooks.FindBuilder(cursor.X, cursor.Z) : null;
            if (!_controller.HasCursorPeer) return;
            if (!HasChanged(cursor, _sent) && Elapsed(_lastSend, now) < KeepAliveInterval) return;
            _controller.SendLocalCursor(cursor);
            _lastSend = now;
            _sent = cursor;
        }
        catch (Exception error)
        {
            Disable(error);
        }
    }

    internal void Draw()
    {
        if (_disabled || _view == null) return;
        var now = Stopwatch.GetTimestamp();
        try
        {
            var gui = _gui ??= new ReflectionGui();
            gui.Initialize();
            _labelStyle ??= gui.Style("label", 12, Cyan, bold: true, center: true);
            if (_builder != null && _view.TryProject(_hovered, out var builderX, out var builderY, out var builderWidth, out _))
            {
                var text = "Built by " + _builder;
                var builderLabelWidth = LabelWidth(text);
                var box = new GuiRect(Math.Clamp(builderX - builderLabelWidth / 2, 0, Math.Max(0, builderWidth - builderLabelWidth)), Math.Max(0, builderY - 39), builderLabelWidth, 22);
                gui.Fill(box, Shadow);
                gui.Label(box, text, _labelStyle);
            }

            if (_controller.CurrentRemoteCursor is not { Position.Visible: true } sample ||
                Elapsed(sample.ReceivedAt, now) >= RemoteTimeout)
            {
                _lastReceived = 0;
                return;
            }
            var friend = _controller.FriendName;

            if (_lastReceived != sample.ReceivedAt)
            {
                _from = _lastReceived == 0 ? sample.Position : Interpolated(now);
                _to = sample.Position;
                _lastReceived = sample.ReceivedAt;
            }

            if (_view.TryProject(Interpolated(now), out var x, out var y, out var width, out var height, keepOnScreen: true))
            {
                gui.Fill(new GuiRect(x - 8, y - 2, 16, 4), Shadow);
                gui.Fill(new GuiRect(x - 2, y - 8, 4, 16), Shadow);
                gui.Fill(new GuiRect(x - 7, y - 1, 14, 2), Cyan);
                gui.Fill(new GuiRect(x - 1, y - 7, 2, 14), Cyan);
                var labelWidth = LabelWidth(friend);
                var label = new GuiRect(x + labelWidth + 12 < width ? x + 10 : Math.Max(0, x - labelWidth - 10),
                    Math.Clamp(y - 12, 0, Math.Max(0, height - 22)), labelWidth, 21);
                gui.Fill(label, Shadow);
                gui.Label(label, friend, _labelStyle);
            }

            var clickAge = Elapsed(sample.ClickedAt, now);
            if (clickAge < ClickDuration && _view.TryProject(sample.ClickPoint, out var clickX, out var clickY, out _, out _))
                DrawClick(gui, clickX, clickY, (float)(clickAge / ClickDuration));
        }
        catch (Exception error)
        {
            Disable(error);
        }
    }

    private static float LabelWidth(string text) => Math.Clamp(text.Length * 7f + 16, 52, 260);

    private CursorPresence Interpolated(long now)
    {
        var fraction = (float)Math.Clamp(Elapsed(_lastReceived, now) / SampleInterval, 0, 1);
        return new CursorPresence(true,
            _from.X + (_to.X - _from.X) * fraction,
            _from.Y + (_to.Y - _from.Y) * fraction,
            _from.Z + (_to.Z - _from.Z) * fraction, _to.Click);
    }

    private static void DrawClick(ReflectionGui gui, float x, float y, float progress)
    {
        var radius = 10 + 13 * progress;
        var color = Cyan with { A = 1 - progress };
        gui.Fill(new GuiRect(x - radius, y - radius, radius * 2, 2), color);
        gui.Fill(new GuiRect(x - radius, y + radius, radius * 2, 2), color);
        gui.Fill(new GuiRect(x - radius, y - radius, 2, radius * 2), color);
        gui.Fill(new GuiRect(x + radius, y - radius, 2, radius * 2), color);
    }

    private static bool HasChanged(CursorPresence a, CursorPresence b) =>
        a.Visible != b.Visible || a.Click != b.Click || a.Visible &&
        (Math.Abs(a.X - b.X) > 0.03f || Math.Abs(a.Y - b.Y) > 0.03f || Math.Abs(a.Z - b.Z) > 0.03f);

    private static double Elapsed(long since, long now) =>
        since == 0 ? double.PositiveInfinity : (now - since) / (double)Stopwatch.Frequency;

    private void Disable(Exception error)
    {
        _disabled = true;
        _log("The co-op cursor is unavailable. " + OutlandersGameApi.ErrorMessage(error));
    }
}
