using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsFeatures
{
    public const string Providers = "providers";

    public const string Selection = "selection";
}

[Flags]
public enum WorkloadSettingsParts
{
    None = 0,
    Providers = 1,
    Selection = 2,
    All = Providers | Selection,
}

public sealed record WorkloadSettingsRows(string ProvidersJson, string SelectionJson)
{
    public static WorkloadSettingsRows From(WorkloadOrchestratorSettings document) =>
        new(
            (JsonSerializer.SerializeToNode(document.Providers) ?? new JsonObject()).ToJsonString(),
            JsonSerializer.Serialize(document.Selection()));

    public bool SameProviders(WorkloadSettingsRows other) => JsonNode.DeepEquals(JsonNode.Parse(ProvidersJson), JsonNode.Parse(other.ProvidersJson));

    public bool SameSelection(WorkloadSettingsRows other) => JsonNode.DeepEquals(JsonNode.Parse(SelectionJson), JsonNode.Parse(other.SelectionJson));

    public WorkloadOrchestratorSettings ToDocument(bool reconciliationPaused)
    {
        var selection = (JsonNode.Parse(SelectionJson) as JsonObject ?? new JsonObject()).Deserialize<WorkloadOrchestratorConfig>()!;
        var providers = JsonSerializer.Deserialize<Dictionary<WorkloadProviderId, JsonElement>>(ProvidersJson)
            ?? new Dictionary<WorkloadProviderId, JsonElement>();
        return WorkloadSettingsDefaults.Initial().WithSelection(selection) with { Providers = providers, ReconciliationPaused = reconciliationPaused };
    }
}
