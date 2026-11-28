using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Workloads;

public static class ReeveBootstrapValueProvider
{
    public const string InstanceIdKey = "instanceId";
    public const string SpecHashKey = "specHash";

    public static IReadOnlyDictionary<string, BootstrapValue> Resolve(ReeveBootstrapInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return new Dictionary<string, BootstrapValue>(StringComparer.Ordinal)
        {
            ["gatewayUrl"] = BootstrapValue.Literal(ComposeGatewayUrl(inputs.GatewayBaseUrl, inputs.InstanceId)),
            ["backendBaseUrl"] = BootstrapValue.Literal(inputs.BackendBaseUrl),
            ["workloadToken"] = BootstrapValue.HostCredential(ReeveCredentials.GatewayToken),
            ["trustedCaCertificates"] = BootstrapValue.UnhashedLiteral(inputs.TrustedCaCertificates ?? string.Empty),
        };
    }

    public static IReadOnlyDictionary<string, BootstrapValue> WithLibraryKeys(
        IReadOnlyDictionary<string, BootstrapValue> values, Guid instanceId)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new Dictionary<string, BootstrapValue>(values, StringComparer.Ordinal)
        {
            [InstanceIdKey] = BootstrapValue.Literal(instanceId.ToString("D")),
            [SpecHashKey] = BootstrapValue.SpecHash,
        };
    }

    public static string? LiteralOf(IReadOnlyDictionary<string, BootstrapValue> values, string key)
        => values.TryGetValue(key, out var value) && value.Kind == ResolvedEnvKind.Literal ? value.Value : null;

    public static string? ComposeGatewayUrl(string? baseUrl, Guid instanceId)
        => WorkloadGatewayRoute.Compose(baseUrl, instanceId);
}

public sealed record ReeveBootstrapInputs
{
    public required Guid InstanceId { get; init; }

    public string? GatewayBaseUrl { get; init; }

    public string? BackendBaseUrl { get; init; }

    public string? TrustedCaCertificates { get; init; }
}
