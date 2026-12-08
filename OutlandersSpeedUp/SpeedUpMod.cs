using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(OutlandersSpeedUp.SpeedUpMod), "Outlanders Speed Up", "1.0.1", "Marfeyx")]
[assembly: MelonGame("Pomelo Games", "Outlanders")]

namespace OutlandersSpeedUp;

public sealed class SpeedUpMod : MelonMod
{
    private const int PausedIndex = -2;
    private const int NormalIndex = -1;
    private const float FasterSpeed = 15f;
    private const float FastestSpeed = 30f;
    private static readonly List<SpeedReadout> Readouts = new();

    public override void OnLateUpdate()
    {
        if (Readouts.Count == 0 || !WorldBehaviour.HasInstance())
            return;

        var world = WorldBehaviour.Instance;

        var speed = world.TimeMultiplier;
        foreach (var readout in Readouts)
        {
            if (readout.Label)
                readout.SetSpeed(speed);
        }
    }

    [HarmonyPatch(typeof(TimePanel), nameof(TimePanel.Start))]
    private static class DesktopPanel
    {
        private static void Postfix(TimePanel __instance) => AddReadout(__instance);
    }

    [HarmonyPatch(typeof(TimePanelPocket), nameof(TimePanelPocket.Awake))]
    private static class PocketPanel
    {
        private static void Postfix(TimePanelPocket __instance) => AddReadout(__instance);
    }

    private static void AddReadout(TimePanelBase panel)
    {
        // Some HUD layouts already have a readout driven by the game's speed selector.
        if (panel.MultiplierText || !panel.FastForwardButton || !panel.DayText || !panel.DayText.Target)
            return;

        Readouts.RemoveAll(readout => !readout.Label);
        var button = panel.FastForwardButton.transform;
        if (button.Find("SpeedMultiplier"))
            return;

        var labelObject = new GameObject("SpeedMultiplier", Il2CppInterop.Runtime.Il2CppType.Of<RectTransform>());
        var label = labelObject.AddComponent<TextMeshProUGUI>();
        var rect = label.rectTransform;
        rect.SetParent(button, false);
        rect.anchorMin = new Vector2(0f, 0f);
        rect.anchorMax = new Vector2(1f, 0f);
        rect.pivot = new Vector2(0.5f, 1f);
        rect.anchoredPosition = new Vector2(0f, 6f);
        rect.sizeDelta = new Vector2(0f, 18f);

        label.font = panel.DayText.Target.font;
        label.fontSize = 16f;
        label.alignment = TextAlignmentOptions.Center;
        label.color = panel.DayText.Target.color;
        label.raycastTarget = false;
        labelObject.SetActive(false);
        Readouts.Add(new SpeedReadout(label));
    }

    private sealed class SpeedReadout
    {
        private float _displayedSpeed = float.NaN;

        public SpeedReadout(TextMeshProUGUI label) => Label = label;

        public TextMeshProUGUI Label { get; }

        public void SetSpeed(float speed)
        {
            if (_displayedSpeed == speed)
                return;

            _displayedSpeed = speed;
            Label.gameObject.SetActive(speed > 1f);
            if (speed > 1f)
                Label.text = speed.ToString("0.##", CultureInfo.InvariantCulture) + "x";
        }
    }

    [HarmonyPatch(typeof(WorldBehaviour), nameof(WorldBehaviour.Awake))]
    private static class WorldAwake
    {
        private static void Prefix(WorldBehaviour __instance)
        {
            var original = __instance.TimeMultipliers;
            if (original == null || original.Length == 0)
                return;

            var addFaster = !Contains(original, FasterSpeed);
            var addFastest = !Contains(original, FastestSpeed);
            if (!addFaster && !addFastest)
                return;

            var speeds = new Il2CppStructArray<float>(
                original.Length + Convert.ToInt32(addFaster) + Convert.ToInt32(addFastest));
            var next = original.Length;
            for (var index = 0; index < original.Length; index++)
                speeds[index] = original[index];
            if (addFaster)
                speeds[next++] = FasterSpeed;
            if (addFastest)
                speeds[next] = FastestSpeed;

            __instance.TimeMultipliers = speeds;
        }

        private static bool Contains(Il2CppStructArray<float> speeds, float speed)
        {
            for (var index = 0; index < speeds.Length; index++)
            {
                if (speeds[index] == speed)
                    return true;
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(TimePanelBase), nameof(TimePanelBase.Accelerate))]
    private static class FastForwardButton
    {
        private static bool Prefix() => SelectNextSpeed(returnToNormal: false);
    }

    [HarmonyPatch(typeof(TimePanelPocket), nameof(TimePanelPocket.Accelerate))]
    private static class PocketFastForwardButton
    {
        private static bool Prefix() => SelectNextSpeed(returnToNormal: true);
    }

    private static bool SelectNextSpeed(bool returnToNormal)
    {
        if (!WorldBehaviour.HasInstance())
            return true;

        var world = WorldBehaviour.Instance;
        if (world.TimeMultipliers is not { Length: > 1 } speeds)
            return true;

        if (world.BlockTimeSetting || WorldBehaviour.GamePaused)
            return false;

        var currentIndex = world.TimeMultiplierIndex;
        // Night fast-forward owns the speed until dawn, but a HUD pause still needs a way to resume.
        if (world.fastForwardMode && currentIndex != PausedIndex)
            return false;

        var nextIndex = Math.Max(0, currentIndex + 1);
        if (nextIndex >= speeds.Length)
            nextIndex = returnToNormal ? NormalIndex : 0;

        world.UserSetTimeMultiplierIndex(nextIndex);
        return false;
    }
}
