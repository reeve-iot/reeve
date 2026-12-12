using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PluginPoolsOptions
{
    public const string SectionName = "Plugins:Pools";

    public int HeartbeatSeconds { get; set; } = PoolLiveness.DefaultHeartbeatSeconds;

    public DefaultPoolOptions Default { get; set; } = new();

    public PoolEgressProxyOptions? EgressProxy { get; set; }

    public TimeSpan SessionGrace() =>
        TimeSpan.FromSeconds(HeartbeatSeconds) * PoolLiveness.Multiple + PoolDeadlines.SessionEndExit;
}

public sealed class PoolEgressProxyOptions
{
    public string? ListenAddress { get; set; }

    public int? Port { get; set; }

    public string? AdvertisedHost { get; set; }

    public bool IsSet => ListenAddress is not null || Port is not null || AdvertisedHost is not null;
}

public enum DefaultPoolLaunch
{
    Child,
    None,
}

public sealed class DefaultPoolOptions
{
    internal const string HostFileName = "Reeve.PluginHost.dll";

    public DefaultPoolLaunch Launch { get; set; } = DefaultPoolLaunch.Child;

    public string? HostPath { get; set; }

    public string? Token { get; set; }

    public int RequiredProcesses { get; set; } = PluginPool.DefaultRequiredProcesses;

    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RestartDelay { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan RestartDelayMax { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan StableAfter { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public string ResolveHostPath() =>
        Path.GetFullPath(HostPath ?? Path.Combine(AppContext.BaseDirectory, HostFileName));
}

internal sealed class PluginPoolsOptionsValidator : IValidateOptions<PluginPoolsOptions>
{
    private const string KeyPrefix = PluginPoolsOptions.SectionName + ":Default:";
    private const string EgressKeyPrefix = PluginPoolsOptions.SectionName + ":EgressProxy:";
    private const int MaxHostLength = 253;

    public ValidateOptionsResult Validate(string? name, PluginPoolsOptions options)
    {
        var pool = options.Default;
        var failures = new List<string>();
        if (options.HeartbeatSeconds is < 1 or > 30)
        {
            failures.Add($"{PluginPoolsOptions.SectionName}:{nameof(PluginPoolsOptions.HeartbeatSeconds)} must be between 1 and 30 seconds.");
        }

        if (!Enum.IsDefined(pool.Launch))
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.Launch)} must be Child or None.");
        }
        else if (pool.Launch == DefaultPoolLaunch.None)
        {
            ValidateConnectingToken(failures, pool.Token);
        }
        else
        {
            ValidateLaunchedPool(failures, pool);
        }

        if (!PluginPool.IsRequiredProcesses(pool.RequiredProcesses))
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.RequiredProcesses)} must be 0 or 1. {PluginPool.RequiredProcessesRuleText}");
        }

        ValidateEgressProxy(failures, options.EgressProxy);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateConnectingToken(List<string> failures, string? token)
    {
        if (token is null)
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.Token)} is required while {KeyPrefix}{nameof(DefaultPoolOptions.Launch)} is None: set it to the token of the pool that connects as the default pool, or set {KeyPrefix}{nameof(DefaultPoolOptions.Launch)} to Child.");
        }
        else if (!PoolTokens.TryParse(token))
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.Token)} is not a pool token: it is {PoolTokens.Prefix} followed by 43 URL-safe base64 characters.");
        }
    }

    private static void ValidateLaunchedPool(List<string> failures, DefaultPoolOptions pool)
    {
        if (pool.Token is not null)
        {
            failures.Add($"{KeyPrefix}{nameof(DefaultPoolOptions.Token)} is set but {KeyPrefix}{nameof(DefaultPoolOptions.Launch)} is Child, so the backend launches the default pool and no pool connects as it: remove the token, or set {KeyPrefix}{nameof(DefaultPoolOptions.Launch)} to None.");
        }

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
    }

    private static void ValidateEgressProxy(List<string> failures, PoolEgressProxyOptions? section)
    {
        if (section is null || !section.IsSet)
        {
            return;
        }

        var missing = new List<string>();
        if (section.ListenAddress is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.ListenAddress));
        }

        if (section.Port is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.Port));
        }

        if (section.AdvertisedHost is null)
        {
            missing.Add(nameof(PoolEgressProxyOptions.AdvertisedHost));
        }

        if (missing.Count > 0)
        {
            var keys = string.Join(", ", missing.Select(key => EgressKeyPrefix + key));
            failures.Add($"{EgressKeyPrefix.TrimEnd(':')} must set all of ListenAddress, Port and AdvertisedHost or none of them; missing: {keys}.");
        }

        if (section.ListenAddress is not null && !IsAddressLiteral(section.ListenAddress))
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.ListenAddress)} must be an IP address literal such as 0.0.0.0.");
        }

        if (section.Port is < 1 or > 65535)
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.Port)} must be between 1 and 65535.");
        }

        if (section.AdvertisedHost is not null && !IsAdvertisableHost(section.AdvertisedHost))
        {
            failures.Add($"{EgressKeyPrefix}{nameof(PoolEgressProxyOptions.AdvertisedHost)} must be a host name or an IP address literal of at most {MaxHostLength} characters.");
        }
    }

    private static bool IsAddressLiteral(string value) =>
        IPAddress.TryParse(value, out var address)
        && !value.Contains('[')
        && (address.AddressFamily == AddressFamily.InterNetworkV6 || address.ToString() == value);

    private static bool IsAdvertisableHost(string value) =>
        value.Length is > 0 and <= MaxHostLength
        && Uri.CheckHostName(value) != UriHostNameType.Unknown;

    private static void Require(List<string> failures, string key, bool valid, string requirement)
    {
        if (!valid)
        {
            failures.Add($"{KeyPrefix}{key} must be {requirement}.");
        }
    }
}
