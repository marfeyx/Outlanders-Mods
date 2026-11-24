using System;
using System.Buffers.Binary;

namespace OutlandersMultiplayer.Core.Relay;

public readonly struct SteamInviteCode
{
    private const string Prefix = "OW2-";
    private const ulong IndividualSteamId = 0x0110000100000000;
    private const ulong AccountMask = uint.MaxValue;
    private const int KeyLength = 12;
    private const int PayloadLength = sizeof(uint) + KeyLength;

    private SteamInviteCode(ulong steamId, string sessionKey)
    {
        SteamId = steamId;
        SessionKey = sessionKey;
    }

    public ulong SteamId { get; }
    public string SessionKey { get; }

    public static string Encode(ulong steamId, string sessionKey)
    {
        if (!IsIndividualSteamId(steamId))
        {
            throw new ArgumentException("Steam did not return an individual account ID.", nameof(steamId));
        }

        var bytes = new byte[PayloadLength];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)(steamId & AccountMask));
        if (!JoinCode.TryFromBase32(sessionKey.AsSpan(), bytes.AsSpan(sizeof(uint))))
        {
            throw new ArgumentException("The world session key is invalid.", nameof(sessionKey));
        }

        var token = JoinCode.ToBase32(bytes);
        return $"{Prefix}{token.Substring(0, 5)}-{token.Substring(5, 5)}-{token.Substring(10, 5)}-{token.Substring(15, 5)}-{token.Substring(20)}";
    }

    public static bool TryDecode(string? code, out SteamInviteCode invitation)
    {
        invitation = default;
        if (code == null || code.Length > 64 || !code.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = code.Trim().Substring(Prefix.Length).Replace("-", string.Empty).ToUpperInvariant();
        Span<byte> bytes = stackalloc byte[PayloadLength];
        if (!JoinCode.TryFromBase32(token.AsSpan(), bytes)) return false;

        var id = IndividualSteamId | BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (!IsIndividualSteamId(id)) return false;

        invitation = new SteamInviteCode(id, JoinCode.ToBase32(bytes.Slice(sizeof(uint))));
        return true;
    }

    public static bool IsIndividualSteamId(ulong steamId) =>
        (steamId & ~AccountMask) == IndividualSteamId && (steamId & AccountMask) != 0;
}
