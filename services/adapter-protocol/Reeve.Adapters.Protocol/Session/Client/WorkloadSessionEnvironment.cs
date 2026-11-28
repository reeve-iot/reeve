namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>Reads a <see cref="WorkloadSessionOptions"/> from the per-workload secret + bootstrap env.
/// Shared by every sidecar so the env-to-HELLO mapping never drifts; pure over an injected lookup.</summary>
public static class WorkloadSessionEnvironment
{
    /// <summary>Builds options from the process environment, throwing on the first missing/blank required
    /// variable — fail-fast at startup beats a mysterious 401 on connect.</summary>
    public static WorkloadSessionOptions FromEnvironment(
        ProtocolRange? protocol = null,
        TimeSpan? backoffBaseDelay = null,
        TimeSpan? backoffMaxDelay = null) =>
        FromLookup(Environment.GetEnvironmentVariable, protocol, backoffBaseDelay, backoffMaxDelay);

    /// <summary>Builds options from an arbitrary <paramref name="lookup"/> (name → value). See <see cref="FromEnvironment"/>.</summary>
    public static WorkloadSessionOptions FromLookup(
        Func<string, string?> lookup,
        ProtocolRange? protocol = null,
        TimeSpan? backoffBaseDelay = null,
        TimeSpan? backoffMaxDelay = null)
    {
        ArgumentNullException.ThrowIfNull(lookup);

        var rawUrl = Require(lookup, WorkloadSessionOptions.EnvVars.GatewayUrl);
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var gatewayUrl))
        {
            throw new InvalidOperationException($"{WorkloadSessionOptions.EnvVars.GatewayUrl} is not a valid absolute URL.");
        }

        var options = new WorkloadSessionOptions
        {
            GatewayUrl = gatewayUrl,
            WorkloadToken = Require(lookup, WorkloadSessionOptions.EnvVars.WorkloadToken),
            SpecHash = Require(lookup, WorkloadSessionOptions.EnvVars.SpecHash),
            InstanceId = Require(lookup, WorkloadSessionOptions.EnvVars.InstanceId),
            AppVersion = Require(lookup, WorkloadSessionOptions.EnvVars.AppVersion),
            ApiSchema = lookup(WorkloadSessionOptions.EnvVars.ApiSchema),
            BackendBaseUrl = Optional(lookup, WorkloadSessionOptions.EnvVars.BackendBaseUrl),
            Protocol = protocol ?? new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version),
            BackoffBaseDelay = backoffBaseDelay ?? ReconnectBackoff.DefaultBaseDelay,
            BackoffMaxDelay = backoffMaxDelay ?? ReconnectBackoff.DefaultMaxDelay
        };

        return options;
    }

    private static string? Optional(Func<string, string?> lookup, string name)
    {
        var value = lookup(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string Require(Func<string, string?> lookup, string name)
    {
        var value = lookup(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required workload environment variable '{name}' is missing or blank.");
        }

        return value;
    }
}
