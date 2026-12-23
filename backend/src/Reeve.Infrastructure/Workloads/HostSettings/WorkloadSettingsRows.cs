using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsFeatures
{
    public const string Providers = "providers";

    public const string Selection = "selection";

    public const string ConfiguredProviders = "configured-providers";
}

[Flags]
public enum WorkloadSettingsParts
{
    None = 0,
    Providers = 1,
    Selection = 2,
    All = Providers | Selection,
}

public sealed record WorkloadSettingsRows(string ProvidersJson, string SelectionJson, string? ConfiguredProvidersJson)
{
    public static WorkloadSettingsRows From(WorkloadOrchestratorSettings document) =>
        new(
            (JsonSerializer.SerializeToNode(document.Providers) ?? new JsonObject()).ToJsonString(),
            JsonSerializer.Serialize(document.Selection()),
            document.ConfiguredProviders is { } configured
                ? JsonSerializer.Serialize(configured.Select(provider => provider.Value).Order(StringComparer.Ordinal))
                : null);

    public bool SameProviders(WorkloadSettingsRows other) =>
        JsonNode.DeepEquals(JsonNode.Parse(ProvidersJson), JsonNode.Parse(other.ProvidersJson))
        && JsonNode.DeepEquals(Parsed(ConfiguredProvidersJson), Parsed(other.ConfiguredProvidersJson));

    public bool SameSelection(WorkloadSettingsRows other) => JsonNode.DeepEquals(JsonNode.Parse(SelectionJson), JsonNode.Parse(other.SelectionJson));

    public WorkloadOrchestratorSettings ToDocument(bool reconciliationPaused)
    {
        var selection = (JsonNode.Parse(SelectionJson) as JsonObject ?? new JsonObject()).Deserialize<WorkloadOrchestratorConfig>()!;
        var providers = JsonSerializer.Deserialize<Dictionary<WorkloadProviderId, JsonElement>>(ProvidersJson)
            ?? new Dictionary<WorkloadProviderId, JsonElement>();
        return WorkloadSettingsDefaults.Initial().WithSelection(selection) with
        {
            Providers = providers,
            ConfiguredProviders = ConfiguredProvidersJson is null
                ? null
                : JsonSerializer.Deserialize<string[]>(ConfiguredProvidersJson)!.Select(WorkloadProviderId.Parse).ToArray(),
            ReconciliationPaused = reconciliationPaused,
        };
    }

    private static JsonNode? Parsed(string? json) => json is null ? null : JsonNode.Parse(json);
}
