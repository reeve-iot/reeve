using System.Text;

namespace Reeve.PluginAbstractions.Onboarding;

/// <summary>Context handed to a client before it presents an onboarding flow. No Wi-Fi credential and no passcode,
/// but the Thread dataset embeds the network key: a credential, held in memory and NEVER persisted. Stays additive.</summary>
public sealed record OnboardingContext
{
    /// <summary>The Thread operational dataset needed to onboard over IP via the border router; absent when the
    /// host has no Thread network to hand out.</summary>
    public ThreadOperationalDataset? Thread { get; init; }
}

/// <summary>An opaque TLV-encoded Thread operational dataset. <c>OperationalDatasetTlv</c> embeds the Thread
/// network key, so it is a SECRET redacted from <see cref="ToString"/>; <c>BorderAgentId</c> is public.</summary>
public sealed record ThreadOperationalDataset(string OperationalDatasetTlv, string? BorderAgentId = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("OperationalDatasetTlv = ***REDACTED***")
               .Append(", BorderAgentId = ").Append(BorderAgentId);
        return true;
    }
}

/// <summary>The client-supplied inputs that complete onboarding for a single device. <c>Passcode</c> is a SECRET,
/// redacted from <see cref="ToString"/>; the descriptor is for display and validation only.</summary>
public sealed record OnboardingResult(
    NetworkLocation NetworkLocation, string Passcode, DeviceDescriptor DeviceDescriptor)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("NetworkLocation = ").Append(NetworkLocation)
               .Append(", Passcode = ***REDACTED***")
               .Append(", DeviceDescriptor = ").Append(DeviceDescriptor);
        return true;
    }
}

/// <summary>A device's network location, round-tripping through the compact <c>"ip:port"</c> wire form via
/// <see cref="ToString"/> and <see cref="Parse"/>.</summary>
public sealed record NetworkLocation(string IpAddress, int Port)
{
    /// <summary>Renders the location as the compact <c>"ip:port"</c> wire form.</summary>
    public override string ToString() => $"{IpAddress}:{Port}";

    /// <summary>Parses the compact <c>"ip:port"</c> form, splitting on the LAST colon so IPv6 literals survive.</summary>
    public static NetworkLocation Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var idx = value.LastIndexOf(':');
        if (idx <= 0 || idx == value.Length - 1)
            throw new FormatException($"Expected 'ip:port', got '{value}'.");

        var ip = value[..idx];
        if (!int.TryParse(value[(idx + 1)..], out var port))
            throw new FormatException($"Invalid port in '{value}'.");

        return new NetworkLocation(ip, port);
    }
}

/// <summary>A commissionable device's identity descriptor. For DISPLAY and VALIDATION only: not a credential,
/// and it does not identify a Reeve device row.</summary>
public sealed record DeviceDescriptor(int VendorId, int ProductId, int DeviceType);

/// <summary>The outcome of a commissioning attempt.</summary>
public enum CommissionStatus
{
    /// <summary>The node was commissioned onto the fabric successfully.</summary>
    Commissioned,

    /// <summary>Commissioning failed. A provider reporting this MUST leave <see cref="CommissionResult.NodeId"/>
    /// empty: the host reads the node id, not this status, as the fabric discriminator.</summary>
    Failed,

    /// <summary>The node JOINED the fabric but the post-commission read did not finish. NOT a failure: a provider
    /// MUST still carry the node id, or the user is sent to re-pair a device that is already paired.</summary>
    NodeJoinedInterviewIncomplete,
}

/// <summary>The commissioned NODE, not a Reeve device: the device row is created LATER by device-sync, so this
/// type intentionally has no device-shaped member.</summary>
public sealed record CommissionResult(string NodeId, string FabricId, CommissionStatus Status);
