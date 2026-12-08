using System;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(OutlandersPerformance.PerformanceMod), "Outlanders Performance", "1.0.0", "Marfeyx")]
[assembly: MelonGame("Pomelo Games", "Outlanders")]

namespace OutlandersPerformance;

public sealed class PerformanceMod : MelonMod
{
    private const float MinimumPhysicsStep = 1f / 60f;
    private const float FastForwardPhysicsStep = 1f / 30f;

    private bool _enabled = true;
    private bool _available = true;
    private long _nextCheck;
    private GraphicsProfile? _graphics;
    private float _nativeFixedStep;
    private float? _pacedFixedStep;

    public bool IsActive => _graphics != null;
    public bool IsEnabled => _enabled;

    public override void OnUpdate()
    {
        if (!_available) return;
        if (Input.GetKeyDown(KeyCode.F7))
        {
            SetEnabled(!_enabled);
            LoggerInstance.Msg(_enabled ? "Sandbox performance mode enabled." : "Sandbox performance mode disabled.");
        }

        var now = Environment.TickCount64;
        if (now < _nextCheck) return;
        _nextCheck = now + 500;
        UpdateMode();
    }

    public override void OnLateUpdate()
    {
        if (!IsActive) return;

        var current = Time.fixedDeltaTime;
        if (_pacedFixedStep != current) _nativeFixedStep = current;
        var scale = Time.timeScale;
        if (!float.IsFinite(scale) || !float.IsFinite(_nativeFixedStep) || _nativeFixedStep <= 0f) return;

        // The game can leave Unity at a 0.1 ms fixed step. Outlanders advances
        // its ECS clock separately, so we can bound Unity physics catch-up
        // without changing the shared game speed.
        var normalStep = Math.Max(_nativeFixedStep, MinimumPhysicsStep);
        var fastStep = Math.Max(normalStep, FastForwardPhysicsStep);
        var step = Math.Min(normalStep * Math.Max(1f, scale), fastStep);
        if (current != step) Time.fixedDeltaTime = step;
        _pacedFixedStep = step;
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (_available) UpdateMode();
    }

    public override void OnApplicationQuit() => RestoreMode();

    private void UpdateMode()
    {
        try
        {
            var active = _enabled && SandboxReady();
            if (active && _graphics == null)
            {
                _graphics = new GraphicsProfile();
                _graphics.Apply();
            }
            else if (!active)
            {
                RestoreMode();
            }
        }
        catch (Exception error)
        {
            _available = false;
            RestoreMode();
            LoggerInstance.Warning("Sandbox performance mode could not be applied. " + error.GetBaseException().Message);
        }
    }

    private static bool SandboxReady() => WorldBehaviour.HasInstance() && WorldBehaviour.Endless &&
        WorldBehaviour.Instance is { } world && world && world.InitializeComplete;

    private void RestoreMode()
    {
        if (_pacedFixedStep is { } step && Time.fixedDeltaTime == step)
            Time.fixedDeltaTime = _nativeFixedStep;
        _pacedFixedStep = null;

        var graphics = _graphics;
        _graphics = null;
        graphics?.Restore();
    }
}
