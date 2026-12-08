using System;
using OutlandersMultiplayer.Core.Relay;
using OutlandersMultiplayer.Core.Session;

namespace OutlandersMultiplayer.Mod.Overlay;

internal sealed class MultiplayerOverlay
{
    private const long FeedbackDurationMs = 6000;
    private const long CopyConfirmationMs = 2000;
    private static readonly GuiTint Panel = new(0.10f, 0.16f, 0.15f, 0.98f);
    private static readonly GuiTint Edge = new(0.25f, 0.36f, 0.31f);
    private static readonly GuiTint Surface = new(0.15f, 0.23f, 0.20f);
    private static readonly GuiTint Paper = new(0.98f, 0.95f, 0.86f);
    private static readonly GuiTint Muted = new(0.75f, 0.81f, 0.73f);
    private static readonly GuiTint Accent = new(0.92f, 0.79f, 0.45f);
    private static readonly GuiTint Ink = new(0.13f, 0.18f, 0.13f);
    private static readonly GuiTint Alert = new(1f, 0.72f, 0.63f);

    private readonly MultiplayerController _controller;
    private readonly Func<string, string> _pasteJoinCode;
    private ReflectionGui? _gui;
    private object _title = null!;
    private object _label = null!;
    private object _muted = null!;
    private object _error = null!;
    private object _button = null!;
    private object _primary = null!;
    private object _codeStyle = null!;
    private object _field = null!;
    private object _disabled = null!;
    private bool _visible;
    private string _joinCode = string.Empty;
    private string _copiedCode = string.Empty;
    private long _copiedUntil;
    private long _feedbackRevision;
    private long _feedbackUntil;
    private string _toast = string.Empty;

    public MultiplayerOverlay(MultiplayerController controller)
    {
        _controller = controller;
        _pasteJoinCode = PasteJoinCode;
    }

    internal void Update()
    {
        var now = Environment.TickCount64;
        var revision = _controller.State.FeedbackRevision;
        if (_feedbackRevision != revision)
        {
            _feedbackRevision = revision;
            _feedbackUntil = now + FeedbackDurationMs;
        }
        _toast = now < _feedbackUntil ? FeedbackText : string.Empty;
    }

    private string FeedbackText => _controller.State.LastError.Length > 0
        ? _controller.State.LastError
        : _controller.State.Notice;

    internal GuiRect? PointerBounds
    {
        get
        {
            if (_gui == null) return null;
            if (!_visible) return LauncherBounds(_gui.Width);
            var hasError = FeedbackText.Length > 0;
            return PanelBounds(_gui.Width, _controller.HasSession, _controller.WorldCode.Length > 0, hasError);
        }
    }

    public void Draw()
    {
        if (_gui == null) InitializeStyles();
        var gui = _gui!;
        if (gui.KeyDown("F8"))
        {
            _visible = !_visible;
            if (!_visible) gui.ClearFocus();
        }
        if (!_visible)
        {
            var launcher = LauncherBounds(gui.Width);
            var label = _controller.HasSession && !_controller.IsHost && _controller.State.Status == SessionStatus.Joining
                ? "Joining…"
                : "Multiplayer";
            if (DrawButton(launcher, label)) _visible = true;
            gui.ConsumePointer(launcher);
            if (!_visible && _toast.Length > 0)
                DrawFeedback(gui, _toast);
            return;
        }

        var state = _controller.State;
        var active = _controller.HasSession;
        var code = _controller.WorldCode;
        var inWorld = _controller.IsWorldGuest || code.Length > 0;
        var error = FeedbackText;
        var hasError = error.Length > 0;
        var panel = PanelBounds(gui.Width, active, code.Length > 0, hasError);
        var (left, top, width, height) = panel;
        var x = left + 20;
        var inner = width - 40;

        gui.Fill(new GuiRect(left + 2, top + 4, width, height), new GuiTint(0, 0, 0, 0.30f));
        gui.Fill(panel, Edge);
        gui.Fill(new GuiRect(left + 1, top + 1, width - 2, height - 2), Panel);
        gui.Fill(new GuiRect(left + 1, top + 1, width - 2, 3), Accent);
        gui.Label(new GuiRect(x, top + 16, inner - 80, 40), "Multiplayer", _title);
        if (DrawButton(new GuiRect(left + width - 79, top + 19, 59, 32), "Close"))
        {
            _visible = false;
            gui.ClearFocus();
        }

        if (!active)
        {
            gui.Label(new GuiRect(x, top + 57, inner, 44),
                _controller.CanHostWorld ? "Share the sandbox you’re playing." : "Open a sandbox before hosting.", _muted);
            if (DrawButton(new GuiRect(x, top + 105, inner, 43), "Host World", primary: true, enabled: _controller.CanHostWorld))
            {
                _controller.HostWorld();
            }

            gui.Fill(new GuiRect(x, top + 166, inner, 1), Edge);
            gui.Label(new GuiRect(x, top + 177, inner, 22), "Friend’s world code", _label);
            var field = new GuiRect(x, top + 206, inner - 77, 40);
            gui.Fill(field, Surface);
            var submit = gui.KeyDown("Return", requireTextFocus: true) ||
                gui.KeyDown("KeypadEnter", requireTextFocus: true);
            _joinCode = gui.EditCode(field, _joinCode, _field, _muted, _pasteJoinCode);
            if (DrawButton(new GuiRect(x + inner - 69, top + 206, 69, 40), "Paste"))
                _joinCode = PasteJoinCode(_joinCode);

            var canJoin = !string.IsNullOrWhiteSpace(_joinCode);
            if (DrawButton(new GuiRect(x, top + 255, inner, 43), "Join World", enabled: canJoin)
                || (canJoin && submit))
            {
                _controller.JoinWorld(_joinCode);
                if (_controller.HasSession) gui.ClearFocus();
            }
        }
        else if (code.Length > 0)
        {
            gui.Label(new GuiRect(x, top + 59, inner, 22), "World code", _label);
            var codeRect = new GuiRect(x, top + 86, inner - 105, 42);
            gui.Fill(codeRect, Surface);
            gui.Label(codeRect, code, _codeStyle);
            var copied = code == _copiedCode && Environment.TickCount64 < _copiedUntil;
            if (DrawButton(new GuiRect(x + inner - 97, top + 86, 97, 42), copied ? "Copied" : "Copy Code", primary: true))
            {
                gui.Clipboard = code;
                _copiedCode = code;
                _copiedUntil = Environment.TickCount64 + CopyConfirmationMs;
            }
        }

        if (active)
        {
            var statusY = top + (code.Length > 0 ? 137 : 64);
            if (state.LastError.Length == 0)
            {
                gui.Label(new GuiRect(x, statusY, inner, 38), state.StatusText, _muted);
                statusY += 38;
            }
            if (hasError)
                gui.Label(new GuiRect(x, statusY, inner, 60), error, _error);
        }
        else if (hasError)
            gui.Label(new GuiRect(x, top + 300, inner, 60), error, _error);

        if (active)
        {
            var actionY = top + height - 43;
            var split = _controller.CanSyncWorld;
            var actionWidth = split ? (inner - 8) / 2 : inner;
            if (split && DrawButton(new GuiRect(x, actionY, actionWidth, 29), "Sync World"))
                _controller.SyncWorld();
            if (DrawButton(new GuiRect(x + inner - actionWidth, actionY, actionWidth, 29),
                    inWorld ? (_controller.IsHost ? "End Share" : "Leave World") : "Cancel"))
                _controller.LeaveWorld();
        }

        gui.ConsumePointer(panel);
    }

    private string PasteJoinCode(string current)
    {
        if (SteamInviteCode.TryReadPastedCode(_gui!.Clipboard, out var code))
        {
            _controller.State.SetStatus(SessionStatus.Offline, "Offline");
            return code;
        }

        _controller.State.SetError("Copy a single Outlanders world code, then try pasting again.");
        return current;
    }

    private void DrawFeedback(ReflectionGui gui, string message)
    {
        var width = Math.Min(408f, gui.Width - 32f);
        var left = gui.Width - width - 16f;
        const float top = 62f;
        const float height = 72f;
        gui.Fill(new GuiRect(left, top, width, height), Panel);
        gui.Fill(new GuiRect(left, top, 3, height), Alert);
        gui.Label(new GuiRect(left + 13, top + 4, width - 25, height - 8), message, _error);
    }

    private static GuiRect LauncherBounds(int width) => new(width - 164, 16, 148, 38);

    private static GuiRect PanelBounds(int screenWidth, bool active, bool sharing, bool hasError)
    {
        var width = Math.Min(408f, screenWidth - 32f);
        var height = active ? (sharing ? 250 : 198) + (hasError ? 38 : 0) : (hasError ? 370 : 317);
        return new GuiRect(screenWidth - width - 16f, 16, width, height);
    }

    private void InitializeStyles()
    {
        var gui = new ReflectionGui();
        gui.Initialize();
        _title = gui.Style("label", 27, Paper, bold: true);
        _label = gui.Style("label", 15, Paper, bold: true);
        _muted = gui.Style("label", 14, Muted, wrap: true);
        _error = gui.Style("label", 14, Alert, wrap: true);
        _button = gui.Style("label", 15, Paper, bold: true, center: true);
        _primary = gui.Style("label", 15, Ink, bold: true, center: true);
        _codeStyle = gui.Style("label", 13, Accent, bold: true, center: true);
        _field = gui.Style("label", 14, Paper);
        _disabled = gui.Style("label", 15, Muted, bold: true, center: true);
        _gui = gui;
    }

    private bool DrawButton(GuiRect rect, string text, bool primary = false, bool enabled = true)
    {
        var gui = _gui!;
        var hovered = enabled && gui.IsHovered(rect);
        var tint = primary && enabled ? Accent : Surface;
        if (hovered) tint = new GuiTint(tint.R + 0.06f, tint.G + 0.06f, tint.B + 0.06f);

        gui.Fill(rect, enabled ? Edge : Surface);
        gui.Fill(new GuiRect(rect.X + 1, rect.Y + 1, rect.W - 2, rect.H - 2), tint);
        gui.Label(rect, text, primary && enabled ? _primary : enabled ? _button : _disabled);
        return enabled && gui.Button(rect);
    }
}
