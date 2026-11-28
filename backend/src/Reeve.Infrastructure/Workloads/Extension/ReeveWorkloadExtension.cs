using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Workloads.Extension;

public sealed record ReeveWorkloadExtension
{
    public const string ExtensionNamespace = "reeve";

    public WorkloadProtocol Protocol { get; init; } = WorkloadProtocol.Unset;

    public string? ApiSchema { get; init; }

    public static readonly ReeveWorkloadExtension None = new();

    public static ReeveWorkloadExtension Read(WorkloadExtensions? extensions)
    {
        if (extensions?.For(ExtensionNamespace) is not { ValueKind: JsonValueKind.Object } element)
        {
            return None;
        }

        return new ReeveWorkloadExtension
        {
            Protocol = ReadProtocol(element),
            ApiSchema = element.TryGetProperty("apiSchema", out var api) && api.ValueKind == JsonValueKind.String
                ? api.GetString()
                : null,
        };
    }

    private static WorkloadProtocol ReadProtocol(JsonElement element)
    {
        if (!element.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.Object)
        {
            return WorkloadProtocol.Unset;
        }

        return new WorkloadProtocol
        {
            Version = ReadToken(protocol, "version"),
            MinSupported = ReadToken(protocol, "minSupported"),
        };
    }

    private static string ReadToken(JsonElement protocol, string name)
        => protocol.TryGetProperty(name, out var token) && token.ValueKind == JsonValueKind.String
            ? token.GetString() ?? string.Empty
            : string.Empty;
}

public sealed record WorkloadProtocol
{
    public required string Version { get; init; }

    public required string MinSupported { get; init; }

    public static readonly WorkloadProtocol Unset = new() { Version = string.Empty, MinSupported = string.Empty };
}
