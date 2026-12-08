using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace OutlandersMultiplayer.Core.Protocol;

public readonly struct SimulationClockState
{
    public const string SpeedCommandType = "outlanders.time.speed";
    public const int PauseIndex = -2;
    private const int MaxSpeedIndex = 31;
    private const int PayloadSize = 12;

    public SimulationClockState(int speedIndex, float timePassed, float timeScale)
    {
        SpeedIndex = speedIndex;
        TimePassed = timePassed;
        TimeScale = timeScale;
    }

    public int SpeedIndex { get; }
    public float TimePassed { get; }
    public float TimeScale { get; }

    public static int ReadSpeedCommand(string json)
    {
        if (!int.TryParse(json, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
            throw new InvalidDataException("Simulation speed must be a game speed index.");
        ValidateSpeed(index);
        return index;
    }

    public byte[] ToPayload()
    {
        Validate();
        var bytes = new byte[PayloadSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), SpeedIndex);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), BitConverter.SingleToInt32Bits(TimePassed));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), BitConverter.SingleToInt32Bits(TimeScale));
        return bytes;
    }

    public static SimulationClockState FromPayload(byte[] bytes)
    {
        if (bytes.Length != PayloadSize) throw new InvalidDataException("Invalid simulation clock payload length.");
        var state = new SimulationClockState(
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4)),
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4))),
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4))));
        state.Validate();
        return state;
    }

    private void Validate()
    {
        ValidateSpeed(SpeedIndex);
        if (float.IsNaN(TimePassed) || float.IsInfinity(TimePassed) || TimePassed < 0 ||
            float.IsNaN(TimeScale) || float.IsInfinity(TimeScale) || TimeScale is < 0 or > 1_000_000)
            throw new InvalidDataException("Invalid simulation clock state.");
    }

    private static void ValidateSpeed(int index)
    {
        if (index is < PauseIndex or > MaxSpeedIndex)
            throw new InvalidDataException("Simulation speed index is outside the supported range.");
    }
}
