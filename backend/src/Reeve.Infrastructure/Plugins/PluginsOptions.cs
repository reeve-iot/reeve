using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginsOptions
{
    public const string SectionName = "Plugins";

    public PluginDiagnosticsOptions Diagnostics { get; set; } = new();

    public int CacheMaxEntries { get; set; } = PluginMemoryCache.DefaultMaxEntries;

    public int SyncIntervalHours { get; set; } = 6;

    public string? GitHubToken { get; set; }

    public int MaxReleasesPerRepo { get; set; } = 50;

    public long MaxAssetSizeBytes { get; set; } = 50L * 1024L * 1024L;

    public string PluginsDirectory { get; set; } = string.Empty;

    public string? CustomPluginsDirectory { get; set; }

    public TimeSpan RuntimePublishWindow { get; set; } = TimeSpan.FromMilliseconds(250);

    public bool RequireSignature { get; set; } = false;

    public string[] VerifiedPublicKeys { get; set; } = Array.Empty<string>();

    public int AutoUpdateMaxAttempts { get; set; } = 3;

    public AssemblyWatchOptions AssemblyWatch { get; set; } = new();

    public TimeSpan InstanceSweepInterval { get; set; } = TimeSpan.FromSeconds(60);
}

internal sealed class PluginsOptionsValidator(Func<bool>? mlDsaSupported = null) : IValidateOptions<PluginsOptions>
{
    private static readonly TimeSpan Minimum = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Maximum = TimeSpan.FromHours(1);

    public ValidateOptionsResult Validate(string? name, PluginsOptions options)
    {
        if (options.RequireSignature
            && !(mlDsaSupported ?? (() => Reeve.PluginPackaging.PluginSignatureVerifier.IsSupported))())
        {
            return ValidateOptionsResult.Fail(
                "Plugins:RequireSignature is on, but this platform's crypto provider has no "
                + "ML-DSA-65, so no plugin signature can be verified. Run the published Reeve image, or turn the enforcement off.");
        }

        if (options.CacheMaxEntries < 1)
            return ValidateOptionsResult.Fail($"Plugins:CacheMaxEntries must be at least 1. Got '{options.CacheMaxEntries}'.");

        var interval = options.InstanceSweepInterval;
        if (interval < Minimum || interval > Maximum)
        {
            return ValidateOptionsResult.Fail(
                $"Plugins:InstanceSweepInterval must be between 00:00:01 and 01:00:00; it sets how often an enabled "
                + $"instance that is not running is started again. Got '{interval}'.");
        }

        if (PluginInstalledArtifacts.ResolveDevelopmentDirectory(options) is { } development
            && PluginOrphanArtifactBootReporter.IsSameOrNested(development, PluginInstalledArtifacts.ResolveInstallRoot(options)))
        {
            return ValidateOptionsResult.Fail(
                $"Plugins:PluginsDirectory '{options.PluginsDirectory}' contains the directory that installed plugins are written to. "
                + "It names a directory of development builds, which win over installed plugins. Leave it empty, or name a directory that holds only development builds.");
        }

        return ValidateOptionsResult.Success;
    }
}

public sealed class AssemblyWatchOptions
{
    public int IntervalSeconds { get; set; } = 300;
}

public sealed class PluginDiagnosticsOptions
{
    public int CollectTimeoutSeconds { get; set; } = 3;

}

public sealed class PluginDiagnosticsViewOptions
{
    public const string SectionName = "PluginDiagnostics";

    public string[] IframeAllowlist { get; set; } = Array.Empty<string>();
}
