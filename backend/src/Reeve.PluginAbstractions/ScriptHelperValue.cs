namespace Reeve.PluginAbstractions;

/// <summary>The script-facing view of a helper: value-level fields only. Admin fields — config JSON,
/// expression body, dependency keys, timestamps — are deliberately not projected.</summary>
public sealed record ScriptHelperValue
{
    /// <summary>The helper's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The helper's stable name.</summary>
    public required string Name { get; init; }

    /// <summary>The helper type tag, mirroring the entity enum names as a stable string so the script layer
    /// stays decoupled from the domain enum.</summary>
    public required string Type { get; init; }

    /// <summary>The helper's current value as JSON, or <c>null</c> when unset.</summary>
    public string? ValueJson { get; init; }

    /// <summary>The logical device this helper is attached to, or <c>null</c> when free-standing.</summary>
    public Guid? AttachedToLogicalDeviceId { get; init; }
}
