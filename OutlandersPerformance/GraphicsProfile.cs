using System;
using UnityEngine;

namespace OutlandersPerformance;

internal sealed class GraphicsProfile
{
    private readonly Settings _before = Settings.Capture();
    private Settings _applied;

    internal void Apply()
    {
        _applied = new Settings(
            Math.Min(_before.ShadowDistance, 40f),
            _before.Shadows == ShadowQuality.All ? ShadowQuality.HardOnly : _before.Shadows,
            Math.Min(_before.ShadowCascades, 2),
            Math.Min(_before.AntiAliasing, 2),
            Math.Min(_before.LodBias, 0.65f),
            false);

        QualitySettings.shadowDistance = _applied.ShadowDistance;
        QualitySettings.shadows = _applied.Shadows;
        QualitySettings.shadowCascades = _applied.ShadowCascades;
        QualitySettings.antiAliasing = _applied.AntiAliasing;
        QualitySettings.lodBias = _applied.LodBias;
        QualitySettings.realtimeReflectionProbes = _applied.ReflectionProbes;
    }

    internal void Restore()
    {
        // Leave changes made from the game's graphics menu in place.
        if (QualitySettings.shadowDistance == _applied.ShadowDistance) QualitySettings.shadowDistance = _before.ShadowDistance;
        if (QualitySettings.shadows == _applied.Shadows) QualitySettings.shadows = _before.Shadows;
        if (QualitySettings.shadowCascades == _applied.ShadowCascades) QualitySettings.shadowCascades = _before.ShadowCascades;
        if (QualitySettings.antiAliasing == _applied.AntiAliasing) QualitySettings.antiAliasing = _before.AntiAliasing;
        if (QualitySettings.lodBias == _applied.LodBias) QualitySettings.lodBias = _before.LodBias;
        if (QualitySettings.realtimeReflectionProbes == _applied.ReflectionProbes) QualitySettings.realtimeReflectionProbes = _before.ReflectionProbes;
    }

    private readonly record struct Settings(float ShadowDistance, ShadowQuality Shadows, int ShadowCascades,
        int AntiAliasing, float LodBias, bool ReflectionProbes)
    {
        internal static Settings Capture() => new(QualitySettings.shadowDistance, QualitySettings.shadows,
            QualitySettings.shadowCascades, QualitySettings.antiAliasing, QualitySettings.lodBias,
            QualitySettings.realtimeReflectionProbes);
    }
}
