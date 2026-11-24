using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace OutlandersMultiplayer.Mod.Game;

internal sealed class GameInputGate : IDisposable
{
    private static GameInputGate? _active;
    private readonly HarmonyLib.Harmony _harmony = new("marfeyx.outlanders-multiplayer.overlay");
    private readonly Action<string> _log;
    private Type? _inputType;
    private PropertyInfo? _disabled;
    private object? _input;
    private bool _previousDisabled;
    private bool _held;
    private bool _inputError;

    internal GameInputGate(Action<string> log)
    {
        _log = log;
    }

    internal void Install()
    {
        _active = this;
        var prefix = new HarmonyMethod(typeof(GameInputGate).GetMethod(nameof(AllowGameUi), OutlandersGameApi.Static)!);
        foreach (var name in new[] { "UnityEngine.EventSystems.EventSystem", "Il2CppRewired.Integration.UnityUI.RewiredEventSystem" })
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType(name, false))
                .FirstOrDefault(candidate => candidate != null);
            var update = type?.GetMethod("Update", OutlandersGameApi.Instance | BindingFlags.DeclaredOnly);
            if (update == null) continue;
            try
            {
                _harmony.Patch(update, prefix: prefix);
            }
            catch (Exception ex)
            {
                _log("Could not protect multiplayer panel input. " + OutlandersGameApi.ErrorMessage(ex));
            }
        }
    }

    internal void Update(bool open)
    {
        _held = open;
        if (!open && _input == null) return;
        try
        {
            if (!open)
            {
                _disabled?.SetValue(_input, _previousDisabled);
                _input = null;
                return;
            }

            if (_input != null) return;
            var game = OutlandersGameApi.GameAssembly;
            if (game == null) return;
            _inputType ??= OutlandersGameApi.FindType(game, "InputController");
            if (_inputType == null) return;
            _disabled ??= _inputType.GetProperty("Disabled", OutlandersGameApi.Instance);
            var current = OutlandersGameApi.Singleton(_inputType);
            if (current == null || _disabled?.GetValue(current) is not bool disabled) return;
            _disabled.SetValue(current, true);
            _previousDisabled = disabled;
            _input = current;
        }
        catch (Exception ex)
        {
            _input = null;
            if (_inputError) return;
            _log("Could not suspend game controls while the multiplayer panel is open. " + OutlandersGameApi.ErrorMessage(ex));
            _inputError = true;
        }
    }

    public void Dispose()
    {
        Update(false);
        if (_active == this) _active = null;
        _harmony.UnpatchSelf();
    }

    private static bool AllowGameUi() => _active?._held != true;
}
