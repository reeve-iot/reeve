namespace Reeve.PluginAbstractions;

public enum PluginCategory { Input, Output, InputOutput }

public enum PluginConfigFieldType { Text, Integer, Boolean, Password, LargeText, Select }

public enum PluginHealthStatus { Unknown, Healthy, Degraded, Unhealthy, Faulted, NotConfigured }

public sealed record PluginConfigField(
    string Name, string Label, PluginConfigFieldType Type,
    bool Required, bool Sensitive, string? DefaultValue, string? Description)
{
    /// <summary>The choices of a <see cref="PluginConfigFieldType.Select"/> field; null or empty for every other type.
    /// The submitted answer is the chosen option's <see cref="PluginConfigFieldOption.Value"/>, and the plugin validates it.</summary>
    public IReadOnlyList<PluginConfigFieldOption>? Options { get; init; }
}

/// <summary>One choice of a <see cref="PluginConfigFieldType.Select"/> field: <paramref name="Value"/> is what is
/// submitted, <paramref name="Label"/> is what the operator sees.</summary>
public sealed record PluginConfigFieldOption(string Value, string Label);

public sealed record PluginHealthReport(
    PluginHealthStatus Status, string? Message, DateTimeOffset CheckedAtUtc);

/// <param name="LogicalDeviceId">The logical device the snapshot belongs to.</param>
/// <param name="SourceId">The identifier of the source that reported the state.</param>
/// <param name="StateJson">The reported state as JSON, or null when none was reported.</param>
/// <param name="CapturedAtUtc">When the host ingested the state.</param>
/// <param name="SourceTimestampUtc">Device-reported observed-at time, null when unreported. Anything gating on
/// real device-state age must prefer this over <paramref name="CapturedAtUtc"/>, which is ingestion time.</param>
public sealed record DeviceStateSnapshot(
    Guid LogicalDeviceId, string SourceId, string? StateJson, DateTimeOffset CapturedAtUtc,
    DateTimeOffset? SourceTimestampUtc = null)
{
    /// <summary>The canonical values THIS update observed, or null when the publisher carried none — a consumer
    /// re-reading the database sees the NEWEST, which for two changes in one batch is the same value twice.</summary>
    public IReadOnlyDictionary<string, string?>? CanonicalState { get; init; }
}
