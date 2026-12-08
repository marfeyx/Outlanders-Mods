using System;

namespace OutlandersMultiplayer.Core.Protocol;

public static class HandshakeValidator
{
    public static HandshakeResponse ValidateForHost(
        HandshakeRequest request,
        string expectedSessionKey,
        RuntimeCompatibility host,
        string hostSaveHash)
    {
        var reason = ValidateClient(request, expectedSessionKey, host);
        if (reason != null) return Reject(reason);

        if (!IsSha256(hostSaveHash))
        {
            return Reject("The host snapshot does not have a valid save hash.");
        }

        var snapshotRequired = !StringComparer.OrdinalIgnoreCase.Equals(request.SaveHash, hostSaveHash);
        return new HandshakeResponse
        {
            Accepted = true,
            Reason = snapshotRequired ? "Accepted; save resync required." : "Accepted; save state matches host.",
            HostSaveHash = hostSaveHash,
            SnapshotRequired = snapshotRequired
        };
    }

    public static string? ValidateClient(HandshakeRequest request, string expectedSessionKey, RuntimeCompatibility host)
    {
        if (!host.IsComplete)
        {
            return "The host could not determine its runtime compatibility information.";
        }

        if (request.ProtocolVersion != host.ProtocolVersion)
        {
            return $"Multiplayer protocol version {request.ProtocolVersion} does not match host version {host.ProtocolVersion}.";
        }

        if (!StringComparer.Ordinal.Equals(request.ModVersion, host.ModVersion))
        {
            return $"Outlanders Multiplayer mod version {Display(request.ModVersion)} does not match host version {host.ModVersion}.";
        }

        if (!StringComparer.OrdinalIgnoreCase.Equals(request.OutlandersBuildGuid, host.OutlandersBuildGuid))
        {
            return $"Outlanders build {Display(request.OutlandersBuildGuid)} does not match host build {host.OutlandersBuildGuid}.";
        }

        if (!StringComparer.Ordinal.Equals(request.UnityVersion, host.UnityVersion))
        {
            return $"Unity runtime {Display(request.UnityVersion)} does not match host runtime {host.UnityVersion}.";
        }

        if (string.IsNullOrWhiteSpace(expectedSessionKey))
        {
            return "The host session key is missing.";
        }

        if (string.IsNullOrWhiteSpace(request.SessionKey) || request.SessionKey != expectedSessionKey)
        {
            return "Session key is incorrect.";
        }

        if (!StringComparer.Ordinal.Equals(request.SpeedUpVersion, host.SpeedUpVersion))
        {
            const string matchSetup = " Install the same Speed Up version on both PCs or remove Speed Up from both.";
            if (string.IsNullOrEmpty(request.SpeedUpVersion))
                return "Outlanders Speed Up is installed on the host only." + matchSetup;
            if (string.IsNullOrEmpty(host.SpeedUpVersion))
                return "Outlanders Speed Up is installed on the guest only." + matchSetup;
            return $"Outlanders Speed Up version {request.SpeedUpVersion} does not match host version {host.SpeedUpVersion}." + matchSetup;
        }

        if (!string.IsNullOrEmpty(request.SaveHash) && !IsSha256(request.SaveHash))
        {
            return "Client save hash is not a valid SHA-256 value.";
        }

        return null;
    }

    private static HandshakeResponse Reject(string reason)
    {
        return new HandshakeResponse { Accepted = false, Reason = reason };
    }

    private static bool IsSha256(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static string Display(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "<unavailable>" : value;
    }
}
