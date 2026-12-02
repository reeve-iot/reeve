using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PluginPoolsOptions
{
    public const string SectionName = "Plugins:Pools";

    public DefaultPoolOptions Default { get; set; } = new();
}

public sealed class DefaultPoolOptions
{
    internal const string HostFileName = "Reeve.PluginHost.dll";

    public string? HostPath { get; set; }

    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RestartDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan RestartDelayMax { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan StableAfter { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public int HeartbeatSeconds { get; set; } = 5;

    public IList<string> Types { get; set; } = [];

    public string ResolveHostPath() =>
        Path.GetFullPath(HostPath ?? Path.Combine(AppContext.BaseDirectory, HostFileName));
}

internal sealed class PluginPoolsOptionsValidator : IValidateOptions<PluginPoolsOptions>
{
    private const string KeyPrefix = PluginPoolsOptions.SectionName + ":Default:";

    public ValidateOptionsResult Validate(string? name, PluginPoolsOptions options)
    {
        var pool = options.Default;
        var failures = new List<string>();
        if (pool.HostPath is not null && string.IsNullOrWhiteSpace(pool.HostPath))
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.HostPath)} must not be empty. Leave it unset to use the Reeve.PluginHost.dll beside the backend.");
        }
        else
        {
            var hostPath = pool.ResolveHostPath();
            if (!File.Exists(hostPath))
            {
                failures.Add($"The pool host file '{hostPath}' does not exist. Set {KeyPrefix}HostPath to the Reeve.PluginHost.dll of this build.");
            }
        }

        Require(failures, nameof(DefaultPoolOptions.StartTimeout), pool.StartTimeout >= TimeSpan.FromSeconds(1) && pool.StartTimeout <= TimeSpan.FromMinutes(5), "between 1 second and 5 minutes");
        Require(failures, nameof(DefaultPoolOptions.RestartDelay), pool.RestartDelay >= TimeSpan.FromMilliseconds(100) && pool.RestartDelay <= pool.RestartDelayMax, "at least 100 milliseconds and at most RestartDelayMax");
        Require(failures, nameof(DefaultPoolOptions.RestartDelayMax), pool.RestartDelayMax <= TimeSpan.FromMinutes(5), "at most 5 minutes");
        Require(failures, nameof(DefaultPoolOptions.StableAfter), pool.StableAfter >= pool.RestartDelayMax, "at least RestartDelayMax");
        Require(failures, nameof(DefaultPoolOptions.ShutdownTimeout), pool.ShutdownTimeout >= TimeSpan.FromSeconds(1) && pool.ShutdownTimeout <= TimeSpan.FromSeconds(60), "between 1 and 60 seconds");
        if (pool.HeartbeatSeconds is < 1 or > 30)
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.HeartbeatSeconds)} must be between 1 and 30 seconds.");
        }

        if (pool.Types.Any(string.IsNullOrWhiteSpace))
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.Types)} must not contain an empty entry. Name each plugin type id that runs in the pool.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Require(List<string> failures, string key, bool valid, string requirement)
    {
        if (!valid)
        {
            failures.Add($"{KeyPrefix}{key} must be {requirement}.");
        }
    }
}
