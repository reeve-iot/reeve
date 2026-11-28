namespace Reeve.Application.Plugins;

public sealed class PluginInstallRequiresConfirmationException : Exception
{
    public PluginInstallRequiresConfirmationException(IReadOnlyList<PluginInstallAnomaly> anomalies)
        : base("Plugin install requires confirmation: " + string.Join(", ", anomalies.Select(a => a.Code)))
        => Anomalies = anomalies;

    public IReadOnlyList<PluginInstallAnomaly> Anomalies { get; }
}

public sealed record PluginInstallAnomaly(string Code, string Severity, string? Previous, string? Candidate);
