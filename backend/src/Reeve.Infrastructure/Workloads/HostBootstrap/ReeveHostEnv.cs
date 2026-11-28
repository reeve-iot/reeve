using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class ReeveHostEnv
{
    public const string ApiSchemaEnv = "REEVE_API_SCHEMA";
    private const string ExtensionNamespace = "reeve";

    public static IReadOnlyList<ResolvedEnvVar> Contribute(WorkloadManifest workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        return Contribute(workload.Extensions);
    }

    public static IReadOnlyList<ResolvedEnvVar> Contribute(WorkloadExtensions? extensions)
    {
        var apiSchema = extensions?.For(ExtensionNamespace) is { ValueKind: JsonValueKind.Object } reeve
            && reeve.TryGetProperty("apiSchema", out var value) && value.ValueKind is JsonValueKind.String
                ? value.GetString()
                : null;
        return string.IsNullOrWhiteSpace(apiSchema)
            ? []
            : [new ResolvedEnvVar { Name = ApiSchemaEnv, Kind = ResolvedEnvKind.Literal, Value = apiSchema }];
    }
}
