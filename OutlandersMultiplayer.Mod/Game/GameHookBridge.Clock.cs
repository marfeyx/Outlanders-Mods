using System;
using System.Globalization;
using System.Reflection;
using OutlandersMultiplayer.Core.Protocol;

namespace OutlandersMultiplayer.Mod.Game;

public sealed partial class GameHookBridge
{
    private MethodInfo? _setUserSpeed;
    private MethodInfo? _setWorldClock;
    private PropertyInfo? _nativeClock;
    private PropertyInfo? _speedIndex;
    private PropertyInfo? _speedOptions;
    private PropertyInfo? _blockTimeSetting;
    private PropertyInfo? _menuPaused;
    private PropertyInfo? _clockScale;
    private FieldInfo? _clockElapsed;
    private long _nextClockSample;
    private SimulationClockState? _pendingClockState;
    private int _pendingClockGeneration;
    private bool _reportedClockFailure;

    private void InstallClockHooks(Type worldType)
    {
        var binding = OutlandersGameApi.Instance;
        _nativeClock = OutlandersGameApi.RequireProperty(worldType, "Clock", binding);
        _speedIndex = OutlandersGameApi.RequireProperty(worldType, "TimeMultiplierIndex", binding);
        _speedOptions = OutlandersGameApi.RequireProperty(worldType, "TimeMultipliers", binding);
        _blockTimeSetting = OutlandersGameApi.RequireProperty(worldType, "BlockTimeSetting", binding);
        _menuPaused = worldType.GetProperty("GamePaused", binding | OutlandersGameApi.Static);
        _clockScale = OutlandersGameApi.RequireProperty(_nativeClock.PropertyType, "TimeScale", binding);
        _clockElapsed = _nativeClock.PropertyType.GetField("TimePassed", binding)
            ?? throw new MissingFieldException("Clock", "TimePassed");
        _setWorldClock = OutlandersGameApi.RequireMethod(worldType, "SetClock", binding, _nativeClock.PropertyType);
        _setUserSpeed = OutlandersGameApi.RequireMethod(worldType, "UserSetTimeMultiplierIndex", binding, typeof(int));
        PatchPrefix(_setUserSpeed, nameof(UserSpeedPrefix));
        PatchPrefix(OutlandersGameApi.RequireMethod(worldType, "UserPauseTime", binding, typeof(bool), typeof(bool)),
            nameof(UserPausePrefix));
    }

    private static bool UserSpeedPrefix(object __instance, int __0) =>
        _active?.CaptureSpeed(__instance, __0) ?? true;

    private static bool UserPausePrefix(object __instance) =>
        _active?.CaptureSpeed(__instance, SimulationClockState.PauseIndex) ?? true;

    private bool CaptureSpeed(object world, int index)
    {
        if (_applyingAcceptedCommand > 0) return true;
        if (_controller.LocalPlayerId == 0) return !_controller.IsWorldGuest;
        try
        {
            if (_blockTimeSetting!.GetValue(world) is true) return true;
            // The built-in cycle wraps past the last available speed to index zero.
            index = index >= ReadSpeedCount(world) ? 0 : Math.Max(SimulationClockState.PauseIndex, index);
            SendGameIntent(SimulationClockState.SpeedCommandType, index.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error)
        {
            _controller.State.SetNotice("Could not share simulation speed. " + OutlandersGameApi.ErrorMessage(error));
        }
        return false;
    }

    private int ReadSpeedCount(object world)
    {
        var options = _speedOptions!.GetValue(world)
            ?? throw new InvalidOperationException("The game speed options are unavailable.");
        return Convert.ToInt32(options.GetType().GetProperty("Length")!.GetValue(options));
    }

    private string? ValidateSpeedIntent(CommandEnvelope command)
    {
        var index = SimulationClockState.ReadSpeedCommand(command.JsonPayload);
        var world = _worldType == null ? null : OutlandersGameApi.Singleton(_worldType);
        if (world == null || _setUserSpeed == null) return "The host’s clock is not ready.";
        if (index >= ReadSpeedCount(world)) return "That simulation speed is unavailable.";
        if (_blockTimeSetting!.GetValue(world) is true || IsGameMenuPaused(world))
            return "Wait for the host to finish the current menu or transition.";
        return null;
    }

    private string? ApplySpeedIntent(CommandEnvelope command)
    {
        var index = SimulationClockState.ReadSpeedCommand(command.JsonPayload);
        if (_controller.IsWorldGuest)
        {
            // A speed command follows any older clock sample in the reliable stream.
            // The next host sample retries the change if the local world is busy.
            _pendingClockState = null;
            try
            {
                if (_setUserSpeed != null && OutlandersGameApi.Singleton(_worldType!) is { } guest &&
                    !IsGameMenuPaused(guest) && _blockTimeSetting!.GetValue(guest) is not true &&
                    index < ReadSpeedCount(guest))
                    ApplySpeed(guest, index);
            }
            catch (Exception error)
            {
                LogClockFailure(error);
            }
            return null;
        }

        var world = _worldType == null ? null : OutlandersGameApi.Singleton(_worldType);
        if (world == null || _setUserSpeed == null) return "The shared clock is not ready.";
        ApplySpeed(world, index);
        _nextClockSample = 0;
        return null;
    }

    private void ApplySpeed(object world, int index)
    {
        if (_speedIndex!.GetValue(world) is int current && current == index) return;
        _applyingAcceptedCommand++;
        try
        {
            _setUserSpeed!.Invoke(world, new object[] { index });
        }
        finally
        {
            _applyingAcceptedCommand--;
        }
    }

    private void UpdateClockSync()
    {
        if (_pendingClockState is { } pending)
        {
            _pendingClockState = null;
            if (_controller.IsWorldGuest && _pendingClockGeneration == _controller.WorldSessionGeneration)
                ApplyClockSample(pending);
        }

        var now = Environment.TickCount64;
        if (!_controller.HasClockRecipient || now < _nextClockSample || _setWorldClock == null) return;
        _nextClockSample = now + 500;
        try
        {
            var world = OutlandersGameApi.Singleton(_worldType!);
            if (world == null || _nativeClock!.GetValue(world) is not { } clock) return;
            var scale = (float)_clockScale!.GetValue(clock)!;
            // The native pause menu freezes the clock while retaining the speed index it will resume at.
            var paused = scale == 0f || IsGameMenuPaused(world);
            if (!paused && _blockTimeSetting!.GetValue(world) is true) return;
            _controller.PublishWorldClock(new SimulationClockState(
                paused ? SimulationClockState.PauseIndex : (int)_speedIndex!.GetValue(world)!,
                (float)_clockElapsed!.GetValue(clock)!,
                paused ? 0f : scale));
        }
        catch (Exception error)
        {
            LogClockFailure(error);
        }
    }

    private void ApplyWorldClock(SimulationClockState state)
    {
        _pendingClockState = state;
        _pendingClockGeneration = _controller.WorldSessionGeneration;
    }

    private void ApplyClockSample(SimulationClockState state)
    {
        if (_setWorldClock == null) return;
        try
        {
            var world = OutlandersGameApi.Singleton(_worldType!);
            if (world == null || IsGameMenuPaused(world) || _blockTimeSetting!.GetValue(world) is true)
                return;
            if (state.SpeedIndex >= ReadSpeedCount(world)) return;
            ApplySpeed(world, state.SpeedIndex);
            if (_nativeClock!.GetValue(world) is not { } clock) return;
            var localTime = (float)_clockElapsed!.GetValue(clock)!;
            // Let small differences settle naturally to avoid rewinding at a day boundary
            // when a sample took part of a second to arrive.
            var tolerance = state.SpeedIndex == SimulationClockState.PauseIndex
                ? 0f
                : Math.Max(1f, state.TimeScale * 0.25f);
            if (Math.Abs(localTime - state.TimePassed) <= tolerance) return;
            _clockElapsed.SetValue(clock, state.TimePassed);
            _setWorldClock.Invoke(world, new[] { clock });
        }
        catch (Exception error)
        {
            LogClockFailure(error);
        }
    }

    private bool IsGameMenuPaused(object world) =>
        _menuPaused?.GetValue(_menuPaused.GetMethod?.IsStatic == true ? null : world) is true;

    private void LogClockFailure(Exception error)
    {
        if (_reportedClockFailure) return;
        _reportedClockFailure = true;
        _log("Could not synchronize the shared clock. " + OutlandersGameApi.ErrorMessage(error));
    }
}
