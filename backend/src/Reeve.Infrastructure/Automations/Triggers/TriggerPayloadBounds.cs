using System.Text;
using System.Text.Json;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations.Triggers;

internal enum TriggerPayloadDropReason
{
    KeyLimit,
    EmptyKey,
    NotSerialisable,
    TooLarge,
    NotWaitStable,
}

internal readonly record struct DroppedPayloadKey(string Key, TriggerPayloadDropReason Reason);

internal static class TriggerPayloadBounds
{
    internal const int MaxKeys = 32;

    internal const int MaxSerializedEntryBytes = 1024;

    internal static readonly string Rule =
        $"A value must serialise to JSON, one key plus its serialised value may not exceed {MaxSerializedEntryBytes} "
        + $"bytes, and one fire may not carry more than {MaxKeys} keys.";

    internal const int MaxReportedDroppedKeys = 16;

    internal const int MaxReportedKeyLength = 64;

    private const int NullLiteralBytes = 4;

    internal static IReadOnlyDictionary<string, object?>? Apply(
        IReadOnlyDictionary<string, object?>? payload,
        out IReadOnlyList<DroppedPayloadKey> droppedKeys,
        out int droppedCount)
    {
        droppedCount = 0;

        if (payload is null || payload.Count == 0)
        {
            droppedKeys = [];
            return null;
        }

        var kept = new Dictionary<string, object?>(StringComparer.Ordinal);
        List<DroppedPayloadKey>? dropped = null;

        foreach (var kvp in payload)
        {
            object? admitted = null;
            var reason = kept.Count >= MaxKeys
                ? TriggerPayloadDropReason.KeyLimit
                : Admit(kvp.Key, kvp.Value, out admitted);

            if (reason.HasValue)
            {
                droppedCount++;
                if (droppedCount <= MaxReportedDroppedKeys)
                {
                    (dropped ??= []).Add(new DroppedPayloadKey(kvp.Key, reason.Value));
                }

                continue;
            }

            kept[kvp.Key] = admitted;
        }

        droppedKeys = dropped is null ? [] : dropped;
        return kept.Count == 0 ? null : kept;
    }

    internal static string Describe(IReadOnlyList<DroppedPayloadKey> droppedKeys, int droppedCount)
    {
        var named = string.Join(", ", droppedKeys.Select(entry => $"{Clip(entry.Key)} ({Describe(entry.Reason)})"));
        var unnamed = droppedCount - droppedKeys.Count;
        return unnamed > 0 ? $"{named}, and {unnamed} more" : named;
    }

    private static string Clip(string key) => key.Length <= MaxReportedKeyLength
        ? key
        : string.Concat(key.AsSpan(0, MaxReportedKeyLength), "…");

    private static string Describe(TriggerPayloadDropReason reason) => reason switch
    {
        TriggerPayloadDropReason.KeyLimit => "over the key limit",
        TriggerPayloadDropReason.EmptyKey => "empty key",
        TriggerPayloadDropReason.NotSerialisable => "not serialisable",
        TriggerPayloadDropReason.TooLarge => "too large",
        TriggerPayloadDropReason.NotWaitStable => "a date does not survive a wait; send an ISO string or a number",
        _ => reason.ToString(),
    };

    private static TriggerPayloadDropReason? Admit(string key, object? value, out object? admitted)
    {
        admitted = null;
        if (string.IsNullOrEmpty(key))
        {
            return TriggerPayloadDropReason.EmptyKey;
        }

        if (value is DateTime or DateTimeOffset)
        {
            return TriggerPayloadDropReason.NotWaitStable;
        }

        if (value is string text && text.Length > MaxSerializedEntryBytes)
        {
            return TriggerPayloadDropReason.TooLarge;
        }

        byte[]? json;
        try
        {
            json = value is null
                ? null
                : JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), WorkflowGraphHelpers.JsonOptions);
        }
        catch (Exception)
        {
            return TriggerPayloadDropReason.NotSerialisable;
        }

        if (Encoding.UTF8.GetByteCount(key) + (json?.Length ?? NullLiteralBytes) > MaxSerializedEntryBytes)
        {
            return TriggerPayloadDropReason.TooLarge;
        }

        admitted = IsScalar(value) ? value : Snapshot(json!);
        return null;
    }

    private static JsonElement Snapshot(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static bool IsScalar(object? value) => value switch
    {
        null or bool or string or char or Guid or TimeSpan or Enum => true,
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => true,
        _ => false,
    };
}
