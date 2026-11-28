using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class ChannelRenumberMapReader
{
    public static bool ButtonListDropped(string? deltas, Guid modelEventId, ILogger? logger)
    {
        if (deltas is null) return false;
        try
        {
            var parsed = JsonSerializer.Deserialize<DescriptorDelta[]>(deltas, CapabilityDescriptorSerialization.Options) ?? [];
            return parsed.Any(delta => delta is { Kind: DescriptorDeltaKind.ChannelRemoved, OldNumber: null }
                && delta.Key == DeviceTargetResolver.ButtonListKey);
        }
        catch (JsonException exception)
        {
            logger?.LogWarning(exception, "Skipping malformed channel delta list for model event {ModelEventId}.", modelEventId);
            return false;
        }
    }

    public static IReadOnlyDictionary<ChannelRenumberKey, string> ReadLabels(string? deltas)
    {
        var result = new Dictionary<ChannelRenumberKey, string>();
        if (deltas is null) return result;
        try
        {
            var parsed = JsonSerializer.Deserialize<DescriptorDelta[]>(deltas, CapabilityDescriptorSerialization.Options) ?? [];
            foreach (var delta in parsed)
                if (delta is { Kind: DescriptorDeltaKind.ChannelRemoved or DescriptorDeltaKind.ChannelRenumbered or DescriptorDeltaKind.ChannelIdentityChanged,
                        Key: not null, OldNumber: not null, Label: { Length: > 0 } label })
                    result.TryAdd(new ChannelRenumberKey(delta.Key, delta.OldNumber.Value), label);
        }
        catch (JsonException)
        {
            result.Clear();
        }
        return result;
    }

    public static IReadOnlyDictionary<ChannelRenumberKey, int?> Read(string? deltas, Guid modelEventId,
        ILogger? logger)
    {
        if (deltas is null) return new Dictionary<ChannelRenumberKey, int?>();
        try
        {
            using var document = JsonDocument.Parse(deltas);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected a delta array.");
            var parsed = JsonSerializer.Deserialize<DescriptorDelta[]>(document, CapabilityDescriptorSerialization.Options) ?? [];
            if (parsed.Any(delta => delta is null)) throw new JsonException("A delta entry was null.");
            var relevant = parsed.Where(delta => delta.Kind is DescriptorDeltaKind.ChannelRenumbered or DescriptorDeltaKind.ChannelIdentityChanged)
                .Where(delta => delta.Key is not null && delta.OldNumber.HasValue);
            var result = new Dictionary<ChannelRenumberKey, int?>();
            foreach (var delta in relevant)
            {
                var key = new ChannelRenumberKey(delta.Key!, delta.OldNumber!.Value);
                if (!result.TryAdd(key, delta.Kind == DescriptorDeltaKind.ChannelIdentityChanged ? null : delta.NewNumber))
                    throw new JsonException($"Duplicate channel delta key '{key.CapabilityKey}:{key.OldNumber}'.");
            }
            return result;
        }
        catch (JsonException exception)
        {
            logger?.LogWarning(exception, "Skipping malformed channel delta map for model event {ModelEventId}.", modelEventId);
            return new Dictionary<ChannelRenumberKey, int?>();
        }
    }
}
