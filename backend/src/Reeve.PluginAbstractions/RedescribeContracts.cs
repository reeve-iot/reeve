namespace Reeve.PluginAbstractions;

/// <summary>Result of a device re-description attempt.</summary>
public abstract record RedescribeResult
{
    private RedescribeResult() { }

    /// <summary>The plugin read the current model and supplies its descriptors.</summary>
    public sealed record Described(
        IReadOnlyList<TypedDiscoveredDevice> Devices,
        IReadOnlyList<string>? ReplacesSourceIds = null,
        IReadOnlyList<SourceChannelReplacement>? Replacements = null) : RedescribeResult;

    /// <summary>The plugin does not support re-description or the call failed.</summary>
    public sealed record NotSupported(string? Reason = null) : RedescribeResult;

    /// <summary>The device or adapter could not be reached.</summary>
    public sealed record Unreachable(string Reason) : RedescribeResult;

    /// <summary>This replica does not hold the connection lease needed for this source; plugins without per-source leases never return it.</summary>
    public sealed record NotOwner : RedescribeResult;
}

public sealed record RedescribeOptions(bool Interview = false, bool IncludeHistory = false);

public sealed record SourceChannelReplacement(string OldSourceId, string? OldChannelSourceId,
    string NewSourceId, int NewChannelNumber)
{
    /// <summary>Identifies the old channel by number when the old channel has no source id.</summary>
    public int? OldChannelNumber { get; init; }
}
