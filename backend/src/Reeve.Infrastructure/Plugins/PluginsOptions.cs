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

    public string PluginsDirectory { get; set; } = "plugins";

    public string? CustomPluginsDirectory { get; set; }

    public TimeSpan TypeCatchUpTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public TimeSpan TypeCatchUpRetryDelay { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan TypeCatchUpRetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan RuntimePublishWindow { get; set; } = TimeSpan.FromMilliseconds(250);

    public bool RequireSignature { get; set; } = false;

    public string[] VerifiedPublicKeys { get; set; } = Array.Empty<string>();

    public int InstallLockWaitSeconds { get; set; } = 120;

    public int RetentionLockWaitSeconds { get; set; } = 120;

    public int AutoUpdateMaxAttempts { get; set; } = 3;
}

internal sealed class PluginsOptionsValidator(Func<bool>? mlDsaSupported = null) : IValidateOptions<PluginsOptions>
{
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

        return ValidateOptionsResult.Success;
    }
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
