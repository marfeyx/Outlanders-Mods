using System.IO;
using System.Text;

namespace OutlandersMultiplayer.Core.Protocol;

public sealed class HandshakeRequest
{
    private const int MaxSpeedUpVersionBytes = 64;

    public string PlayerName { get; set; } = "Player";
    public string SessionKey { get; set; } = string.Empty;
    public ushort ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public string OutlandersBuildGuid { get; set; } = string.Empty;
    public string UnityVersion { get; set; } = string.Empty;
    public string ModVersion { get; set; } = string.Empty;
    public string SpeedUpVersion { get; set; } = string.Empty;
    public string SaveHash { get; set; } = string.Empty;

    public byte[] ToPayload()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        ProtocolStrings.WriteBounded(writer, PlayerName, ProtocolConstants.MaxPlayerNameBytes);
        ProtocolStrings.WriteBounded(writer, SessionKey, ProtocolConstants.MaxSessionKeyBytes);
        ProtocolStrings.WriteBounded(writer, OutlandersBuildGuid, 128);
        ProtocolStrings.WriteBounded(writer, UnityVersion, 32);
        ProtocolStrings.WriteBounded(writer, SaveHash, 128);
        writer.Write(ProtocolVersion);
        ProtocolStrings.WriteBounded(writer, ModVersion, 64);
        if (!string.IsNullOrEmpty(SpeedUpVersion))
            ProtocolStrings.WriteBounded(writer, SpeedUpVersion, MaxSpeedUpVersionBytes);
        writer.Flush();
        return stream.ToArray();
    }

    public static HandshakeRequest FromPayload(byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
        var request = new HandshakeRequest
        {
            PlayerName = ProtocolStrings.ReadBounded(reader, ProtocolConstants.MaxPlayerNameBytes),
            SessionKey = ProtocolStrings.ReadBounded(reader, ProtocolConstants.MaxSessionKeyBytes),
            OutlandersBuildGuid = ProtocolStrings.ReadBounded(reader, 128),
            UnityVersion = ProtocolStrings.ReadBounded(reader, 32),
            SaveHash = ProtocolStrings.ReadBounded(reader, 128)
        };

        if (stream.Position < stream.Length)
        {
            request.ProtocolVersion = reader.ReadUInt16();
            request.ModVersion = ProtocolStrings.ReadBounded(reader, 64);
            if (stream.Position < stream.Length)
                request.SpeedUpVersion = ProtocolStrings.ReadBounded(reader, MaxSpeedUpVersionBytes);
        }
        else
        {
            request.ProtocolVersion = 0;
        }

        return request;
    }
}
