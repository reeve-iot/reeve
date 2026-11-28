using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>Lifecycle state of an onboarding session, surfaced as its string NAME so a client can tolerate a
/// state it has never heard of. Append new members LAST — the mobile wire guard pins the existing ordinals.</summary>
[JsonConverter(typeof(UnknownTolerantEnumConverter<DeviceOnboardingSessionState>))]
public enum DeviceOnboardingSessionState
{
    /// <summary>Created at initiate; the phone drives the OS-side commission.</summary>
    Pending,

    /// <summary>The backend commission is running (a node may have been recorded, awaiting device-sync correlation).</summary>
    Commissioning,

    /// <summary>Terminal success — the commissioned node was correlated to a Reeve device by device-sync.</summary>
    Succeeded,

    /// <summary>Terminal failure — see <see cref="DeviceOnboardingSessionDto.FailureKind"/> / <c>FailureReason</c>.</summary>
    Failed,

    /// <summary>Terminal — the user stopped the setup while still <see cref="Pending"/>, so nothing was committed.
    /// NOT a failure: <see cref="DeviceOnboardingSessionDto.FailureKind"/> stays None and clients must stop polling.</summary>
    Cancelled,

    /// <summary>Terminal sentinel for a state name this build does not define; no server ever emits it. A client
    /// must never re-attempt on it — the device may already have joined the fabric.</summary>
    Unknown,
}

/// <summary>Transient-vs-terminal failure distinction, surfaced as its string NAME. An unrecognised name reads
/// back as <see cref="Unknown"/> rather than throwing, and is deliberately NOT retryable.</summary>
[JsonConverter(typeof(UnknownTolerantEnumConverter<DeviceOnboardingFailureReasonKind>))]
public enum DeviceOnboardingFailureReasonKind
{
    /// <summary>No failure recorded.</summary>
    None,

    /// <summary>A transient failure (e.g. an adapter timeout while the commissioning window plausibly remains open)
    /// — the caller MAY re-<c>complete</c> the SAME session from its durable metadata hold.</summary>
    Retryable,

    /// <summary>A terminal failure the caller must NOT retry.</summary>
    Terminal,

    /// <summary>Never emitted by any server: the sentinel for a failure-kind name this build does not define.
    /// Deliberately NOT <see cref="Retryable"/> — an unreadable classification must not license a re-complete.</summary>
    Unknown,
}

/// <summary>Writes the member NAME, never an ordinal, and maps ANY value this build does not define — unknown
/// name, out-of-range number, null, bool, even a structural value — to <c>Unknown</c>. The read side never throws.</summary>
public sealed class UnknownTolerantEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    private static readonly TEnum UnknownSentinel = Enum.TryParse<TEnum>("Unknown", ignoreCase: false, out var sentinel)
        ? sentinel
        : throw new InvalidOperationException(
            $"{typeof(TEnum).Name} must declare an 'Unknown' member to use {nameof(UnknownTolerantEnumConverter<TEnum>)}.");

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                var name = reader.GetString();
                foreach (var candidate in Enum.GetValues<TEnum>())
                {
                    if (string.Equals(candidate.ToString(), name, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }

                return UnknownSentinel;

            case JsonTokenType.Number when reader.TryGetInt32(out var ordinal):
                var numeric = (TEnum)Enum.ToObject(typeof(TEnum), ordinal);
                return Enum.IsDefined(numeric) ? numeric : UnknownSentinel;

            default:
                _ = reader.TrySkip();
                return UnknownSentinel;
        }
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString() : UnknownSentinel.ToString());
}

/// <summary>A live, offerable, caller-authorized onboarding provider the client may initiate a session against.
/// <see cref="Context"/> may carry a credential, so the controller serving it is <c>[NoResponseCompression]</c>.</summary>
public sealed record DeviceOnboardingOfferDto(
    string Kind,
    Guid PluginInstanceId,
    string DisplayName,
    DeviceOnboardingContextDto Context)
{
    /// <summary>Whether the provider can be used right now; <see langword="false"/> means it did not answer in time,
    /// so <see cref="Context"/> is empty.</summary>
    public bool IsAvailable { get; init; } = true;

    /// <summary>Short, non-secret, operator-facing explanation when <see cref="IsAvailable"/> is false. Never carries
    /// exception detail or provider internals — this string reaches a phone screen.</summary>
    public string? UnavailableReason { get; init; }
}

/// <summary>Onboarding context handed to the client, mirroring the plugin-side context. A Thread dataset in it
/// embeds the network key, so this is a credential on the wire.</summary>
public sealed record DeviceOnboardingContextDto(DeviceOnboardingThreadDatasetDto? Thread = null);

/// <summary>The Thread operational dataset the mobile reads to join Reeve's Thread mesh. OperationalDatasetTlv
/// embeds the Thread network key — SECRET, redacted from <see cref="ToString"/>; BorderAgentId is public.</summary>
public sealed record DeviceOnboardingThreadDatasetDto(string OperationalDatasetTlv, string? BorderAgentId = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("OperationalDatasetTlv = ***REDACTED***")
               .Append(", BorderAgentId = ").Append(BorderAgentId);
        return true;
    }
}

/// <summary>Request body for initiate: the {kind, pluginInstanceId} pair identifying the target, against which
/// per-instance tenancy is enforced.</summary>
public sealed record InitiateDeviceOnboardingRequest([StringLength(64)] string Kind, Guid PluginInstanceId);

/// <summary>A device's network location on the local network. The IP is validated as private-LAN before use.</summary>
public sealed record DeviceOnboardingNetworkLocationDto([StringLength(64)] string IpAddress, int Port);

/// <summary>A commissionable device's identity descriptor — for DISPLAY/VALIDATION only; not a credential.</summary>
public sealed record DeviceOnboardingDeviceDescriptorDto(int VendorId, int ProductId, int DeviceType);

/// <summary>Request body for complete. <see cref="Passcode"/> is the commissioning setup code — SECRET, and
/// redacted from <see cref="ToString"/> via <see cref="PrintMembers"/> so record printing cannot leak it.</summary>
public sealed record CompleteDeviceOnboardingRequest(
    [StringLength(128)] string SessionId,
    DeviceOnboardingNetworkLocationDto NetworkLocation,
    [StringLength(128)] string Passcode,
    DeviceOnboardingDeviceDescriptorDto DeviceDescriptor)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SessionId = ").Append(SessionId)
               .Append(", NetworkLocation = ").Append(NetworkLocation)
               .Append(", Passcode = ***REDACTED***")
               .Append(", DeviceDescriptor = ").Append(DeviceDescriptor);
        return true;
    }
}

/// <summary>The status view of an onboarding session, returned ONLY to the owning principal (a cross-principal read
/// is a not-found). Holds no secret: no passcode, and no context — that is served on the OFFER and never stored.</summary>
public sealed record DeviceOnboardingSessionDto(
    string SessionId,
    string Kind,
    Guid PluginInstanceId,
    DeviceOnboardingSessionState Status,
    string? NodeId,
    DeviceOnboardingFailureReasonKind FailureKind,
    string? FailureReason,
    string? DeviceRef);
