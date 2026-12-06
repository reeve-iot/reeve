namespace Reeve.PluginAbstractions;

/// <summary>Thrown for an in-bag but out-of-scope call, such as a disallowed device id; a wholly ungranted
/// capability is ABSENT from the bag instead, and TryGet returns null.</summary>
public sealed class PluginPermissionDeniedException(string code, string? detail = null)
    : Exception($"Plugin permission '{code}' denied.")
{
    /// <summary>The permission code (PluginPermissions.*) or scope axis that was denied.</summary>
    public string Code { get; } = code;

    /// <summary>Optional human-readable explanation of why the call was denied.</summary>
    public string? Detail { get; } = detail;
}
