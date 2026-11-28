namespace Reeve.PluginAbstractions.Views;

/// <summary>Optional sibling to <see cref="IReevePlugin"/> letting a plugin expose named, server-driven views
/// rendered by the host's generic renderer. The host caps a build at 3 seconds and 404s on timeout.</summary>
public interface IPluginViewProvider
{
    /// <summary>The views this plugin instance exposes (id + label). May be empty.</summary>
    IReadOnlyCollection<PluginViewDescriptor> Views { get; }

    /// <summary>Build the content for the view <paramref name="viewId"/> names, or return <see langword="null"/>
    /// to opt out; the host maps null to a 404. <paramref name="ct"/> is bound to the 3-second build budget.</summary>
    Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct);
}

/// <summary>Declares an available plugin view: a stable <c>ViewId</c>, unique within the instance, that the
/// frontend posts back to <c>GET /api/plugins/instances/{id}/views/{viewId}</c>, plus a display label.</summary>
public sealed record PluginViewDescriptor(string ViewId, string Label);

/// <summary>The frontend dispatches on <c>ComponentKind</c> — <c>Markdown</c>, <c>KeyValue</c> or <c>Iframe</c> —
/// to the diagnostics renderers; Payload is markdown, a JSON object string, or an https URL / HTML document.</summary>
public sealed record PluginViewContent(string ComponentKind, string Payload);
