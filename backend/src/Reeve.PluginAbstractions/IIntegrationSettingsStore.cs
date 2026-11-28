using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginAbstractions;

public interface IIntegrationSettingsStore
{
    Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default);
    Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
    Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default);

    [RequiresUnreferencedCode(ReflectionValueMessage)]
    [RequiresDynamicCode(ReflectionValueMessage)]
    Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken);
    [RequiresUnreferencedCode(ReflectionValueMessage)]
    [RequiresDynamicCode(ReflectionValueMessage)]
    Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken);

    internal const string ReflectionValueMessage =
        "The host binds TValue by reflection. Pass a JsonTypeInfo<TValue> from a source-generated context (web defaults).";

    private const string ElementOnly = "The host binds only a JsonElement, which needs no reflection-built metadata.";

    /// <summary>Writes the value with the caller's generated metadata, so a type its context lacks fails the caller's
    /// build. A context with web defaults stores exactly what the reflection overload stores.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = ElementOnly)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = ElementOnly)]
    Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, JsonTypeInfo<TValue> typeInfo, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken) =>
        SaveValueAsync(integrationKey, settingKey, JsonSerializer.SerializeToElement(value, typeInfo), updatedAtUtc, cancellationToken);

    /// <summary>Reads a value with the caller's generated metadata; <c>default</c> when nothing is stored.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = ElementOnly)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = ElementOnly)]
    async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, JsonTypeInfo<TValue> typeInfo, CancellationToken cancellationToken)
    {
        var stored = await GetValueAsync<JsonElement>(integrationKey, settingKey, cancellationToken).ConfigureAwait(false);
        return stored.ValueKind is JsonValueKind.Undefined ? default : stored.Deserialize(typeInfo);
    }
}
