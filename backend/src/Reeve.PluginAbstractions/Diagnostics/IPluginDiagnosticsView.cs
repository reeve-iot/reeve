namespace Reeve.PluginAbstractions.Diagnostics;

/// <summary>Optional UI descriptor for the diagnostics panel; <see langword="null"/> opts out. The
/// iframe allowlist is a per-operator UX guard, NOT a sandboxing primitive: a native plugin is already trusted code
/// that runs in the pool process shared by the native types assigned to it.</summary>
public interface IPluginDiagnosticsView
{
    /// <summary>Returns <see langword="null"/> to opt out. <paramref name="ct"/> is bound to a
    /// 3-second build budget — the host enforces the timeout.</summary>
    Task<DiagnosticsViewDescriptor?> BuildViewAsync(CancellationToken ct);
}

/// <summary>Tagged-union descriptor. <see cref="ComponentKind"/> is one of <c>Markdown</c>,
/// <c>KeyValueTable</c>, <c>Iframe</c> — a small FIXED set; plugins cannot supply arbitrary components. <see cref="Payload"/>'s shape depends on which.</summary>
public sealed record DiagnosticsViewDescriptor(string ComponentKind, string Payload);
