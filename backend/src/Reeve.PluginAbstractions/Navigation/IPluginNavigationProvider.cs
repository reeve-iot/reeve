namespace Reeve.PluginAbstractions.Navigation;

/// <summary>Lets a LIVE plugin instance contribute sidebar navigation entries, each targeting one of its own views.
/// The coupling is unenforced: an entry whose view does not exist simply 404s when the frontend fetches it.</summary>
public interface IPluginNavigationProvider
{
    /// <summary>The sidebar navigation entries this plugin instance contributes. May be empty.</summary>
    IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries { get; }
}

/// <summary>A single sidebar navigation entry contributed by a plugin, targeting one of its own views. <c>Icon</c>
/// is an optional frontend-resolved name.</summary>
public sealed record PluginNavEntryDescriptor(string Label, string ViewId, string? Icon = null);
