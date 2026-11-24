using OutlandersMultiplayer.Core.Session;
using OutlandersMultiplayer.Mod.Game;
using OutlandersMultiplayer.Mod.Overlay;
using MelonLoader;

[assembly: MelonInfo(typeof(OutlandersMultiplayer.Mod.OutlandersMultiplayerMelon), "Outlanders Multiplayer", "0.2.0", "Marfeyx")]
[assembly: MelonGame("Pomelo Games", "Outlanders")]

namespace OutlandersMultiplayer.Mod;

public sealed class OutlandersMultiplayerMelon : MelonMod
{
    private SessionState? _state;
    private MultiplayerController? _controller;
    private MultiplayerOverlay? _overlay;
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
        _inputGate = new GameInputGate(Log);
        _inputGate.Install();
        _hooks = new GameHookBridge(_controller, Log);
        _hooks.InstallInstrumentation();
        Log("Outlanders Multiplayer initialized.");
    }

    public override void OnUpdate()
    {
        _inputGate?.Update(!_overlayFailed && _overlay?.IsOpen == true);
        _world?.Update();
        _controller?.Poll();
        _hooks?.Update();
    }

    public override void OnGUI()
    {
        if (_overlayFailed) return;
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

    public override void OnApplicationQuit()
    {
        _inputGate?.Dispose();
        _hooks?.Dispose();
        _controller?.Dispose();
    }

    private void Log(string message)
    {
        LoggerInstance.Msg(message);
    }
}
