using System;
using System.Buffers.Binary;

namespace OutlandersMultiplayer.Core.Protocol;

public readonly struct CursorPresence
{
    private const int PayloadSize = 17;
    private const float MaxCoordinate = 1_000_000;

    public CursorPresence(bool visible, float x, float y, float z, uint click)
    {
        Visible = visible;
        X = x;
        Y = y;
        Z = z;
        Click = click;
    }

    public bool Visible { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public uint Click { get; }
    public bool IsValid => ValidCoordinate(X) && ValidCoordinate(Y) && ValidCoordinate(Z);

    public byte[] ToPayload()
    {
        if (!IsValid) throw new ArgumentException("The cursor position is invalid.");
        var bytes = new byte[PayloadSize];
        bytes[0] = Visible ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), Click);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), BitConverter.SingleToInt32Bits(X));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), BitConverter.SingleToInt32Bits(Y));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), BitConverter.SingleToInt32Bits(Z));
        return bytes;
    }

    public static bool TryFromPayload(ReadOnlySpan<byte> bytes, out CursorPresence cursor)
    {
        cursor = default;
        if (bytes.Length != PayloadSize || bytes[0] > 1) return false;

        var value = new CursorPresence(bytes[0] == 1,
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(5))),
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(9))),
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(13))),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(1)));
        if (!value.IsValid) return false;
        cursor = value;
        return true;
    }

    private static bool ValidCoordinate(float value) => Math.Abs(value) <= MaxCoordinate;
}
