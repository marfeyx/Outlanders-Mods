using OutlandersMultiplayer.Core.Session;
using OutlandersMultiplayer.Mod.Game;
using OutlandersMultiplayer.Mod.Overlay;
using MelonLoader;

[assembly: MelonInfo(typeof(OutlandersMultiplayer.Mod.OutlandersMultiplayerMelon), "Outlanders Multiplayer", "0.2.12", "Marfeyx")]
[assembly: MelonGame("Pomelo Games", "Outlanders")]

namespace OutlandersMultiplayer.Mod;

public sealed class OutlandersMultiplayerMelon : MelonMod
{
    private SessionState? _state;
    private MultiplayerController? _controller;
    private MultiplayerOverlay? _overlay;
    private MultiplayerCursorOverlay? _cursorOverlay;
    private GameHookBridge? _hooks;
    private SandboxWorldBridge? _world;
    private GameInputGate? _inputGate;
    private bool _overlayFailed;

    public override void OnInitializeMelon()
    {
        _state = new SessionState();
        _world = new SandboxWorldBridge(Log);
        _controller = new MultiplayerController(_state, Log, world: _world);
        _overlay = new MultiplayerOverlay(_controller);
        _inputGate = new GameInputGate(() => _overlayFailed ? null : _overlay?.PointerBounds, Log);
        _inputGate.Install();
        _hooks = new GameHookBridge(_controller, Log);
        _hooks.InstallInstrumentation();
        _cursorOverlay = new MultiplayerCursorOverlay(_controller, _hooks, Log);
        Log("Outlanders Multiplayer initialized.");
    }

    public override void OnUpdate()
    {
        _world?.Update();
        _controller?.Poll();
        _overlay?.Update();
        _hooks?.Update();
        _cursorOverlay?.Update(_inputGate?.PointerOverPanel == true);
    }

    public override void OnGUI()
    {
        if (!_overlayFailed)
        {
            try
            {
                _overlay?.Draw();
            }
            catch (System.Exception ex)
            {
                _overlayFailed = true;
                Log("The multiplayer panel could not be drawn. " + ex.GetBaseException().Message);
            }
        }
        // Passive markers draw after the interactive panel has assigned its control IDs.
        _cursorOverlay?.Draw();
    }

    public override void OnApplicationQuit()
    {
        _world?.Shutdown();
        _inputGate?.Dispose();
        _hooks?.Dispose();
        _controller?.Dispose();
    }

    private void Log(string message)
    {
        LoggerInstance.Msg(message);
    }
}
