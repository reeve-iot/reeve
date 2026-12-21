using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

public static class CanonicalDescriptor
{
    private static readonly JsonTypeInfo<CapabilityAvailabilityDescriptor> DescriptorTypeInfo =
        CapabilityDescriptorSerialization.Options.GetTypeInfo<CapabilityAvailabilityDescriptor>();

    public static bool Equals(CapabilityAvailabilityDescriptor? left, CapabilityAvailabilityDescriptor? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return string.Equals(Hash(left), Hash(right), StringComparison.Ordinal);
    }

    public static CapabilityAvailabilityDescriptor? Normalize(CapabilityAvailabilityDescriptor? descriptor)
    {
        if (descriptor is null) return null;
        return descriptor with
        {
            Capabilities = descriptor.Capabilities.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(Normalize).ToArray()
        };
    }

    public static string Hash(CapabilityAvailabilityDescriptor? descriptor)
    {
        if (descriptor is null) return "null";
        var normalized = Normalize(descriptor)!;
        var json = JsonSerializer.Serialize(normalized, DescriptorTypeInfo);
        using var document = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) WriteSorted(document.RootElement, writer);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static CapabilityAvailability Normalize(CapabilityAvailability capability)
    {
        var channels = ReadChannels(capability);
        if (capability.Kind != CapabilityKind.Channel) channels = null;
        else channels = channels.Select(NormalizeMembers).ToArray();
        return capability with
        {
            Channels = channels,
            ChannelLabels = null,
            AllowedTokens = capability.AllowedTokens?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Options = CanonicalOptions(capability.Options)
        };
    }

    private static ChannelDeclaration NormalizeMembers(ChannelDeclaration channel) =>
        channel.Members is null
            ? channel
            : channel with
            {
                Members = channel.Members.OrderBy(member => member.Member, StringComparer.Ordinal)
                    .Select(member => member with
                    {
                        AllowedTokens = member.AllowedTokens?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    }).ToArray(),
            };

    public static IReadOnlyList<CapabilityOption> CanonicalOptions(IReadOnlyList<CapabilityOption>? options) =>
        (options ?? []).Select(x => x with
            { Semantics = (x.Semantics ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() })
            .OrderBy(x => x.Token, StringComparer.Ordinal).ToArray();

    public static bool OptionsEqual(IReadOnlyList<CapabilityOption>? left, IReadOnlyList<CapabilityOption>? right) =>
        CanonicalOptions(left).SequenceEqual(CanonicalOptions(right), OptionComparer.Instance);

    public static IReadOnlyList<ChannelDeclaration> ReadChannels(CapabilityAvailability? capability)
    {
        var channels = ReadRawChannels(capability);
        var duplicateIds = channels.Where(x => x.SourceId is not null).GroupBy(x => x.SourceId!, StringComparer.Ordinal)
            .Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        return channels.Select(x => x.SourceId is not null && duplicateIds.Contains(x.SourceId)
                ? x with { SourceId = null } : x).OrderBy(x => x.Number).ToArray();
    }

    public static IReadOnlyList<ChannelDeclaration> ReadRawChannels(CapabilityAvailability? capability)
    {
        if (capability is null || capability.Kind != CapabilityKind.Channel) return [];
        return capability.Channels is { Count: > 0 } declared ? declared : capability.ChannelLabels?.Select(x =>
            new ChannelDeclaration(x.Index, null, x.Label, capability.Controllable)).ToArray() ?? [];
    }

    private static void WriteSorted(JsonElement element, Utf8JsonWriter writer)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(property.Name); WriteSorted(property.Value, writer); }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                WriteSorted(item, writer);
            }

            writer.WriteEndArray();
        }
        else element.WriteTo(writer);
    }
}

file sealed class OptionComparer : IEqualityComparer<CapabilityOption>
{
    public static readonly OptionComparer Instance = new();
    public bool Equals(CapabilityOption? x, CapabilityOption? y) => x is not null && y is not null
        && string.Equals(x.Token, y.Token, StringComparison.Ordinal) && string.Equals(x.SourceId, y.SourceId, StringComparison.Ordinal)
        && (x.Semantics ?? []).SequenceEqual(y.Semantics ?? [], StringComparer.Ordinal);
    public int GetHashCode(CapabilityOption option) => StringComparer.Ordinal.GetHashCode(option.Token);
}
