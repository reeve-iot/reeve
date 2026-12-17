using System.Text.Json;
using System.Text.Json.Nodes;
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
    private const string ProvidersKey = "providers";

    private const string PausedKey = "reconciliationPaused";

    private const string RetiredAllowUnpinnedImagesKey = "allowUnpinnedImages";

    public static WorkloadSettingsRows From(WorkloadOrchestratorSettings document)
    {
        var node = (JsonObject)JsonSerializer.SerializeToNode(document)!;
        var providers = node[ProvidersKey] ?? new JsonObject();
        node.Remove(ProvidersKey);
        node.Remove(PausedKey);
        node.Remove(RetiredAllowUnpinnedImagesKey);
        return new WorkloadSettingsRows(providers.ToJsonString(), node.ToJsonString());
    }

    public bool SameProviders(WorkloadSettingsRows other) => JsonNode.DeepEquals(JsonNode.Parse(ProvidersJson), JsonNode.Parse(other.ProvidersJson));

    public bool SameSelection(WorkloadSettingsRows other) => JsonNode.DeepEquals(JsonNode.Parse(SelectionJson), JsonNode.Parse(other.SelectionJson));

    public WorkloadOrchestratorSettings ToDocument(bool reconciliationPaused)
    {
        var selectionNode = JsonNode.Parse(SelectionJson) as JsonObject ?? new JsonObject();
        selectionNode.Remove(RetiredAllowUnpinnedImagesKey);
        var selection = selectionNode.Deserialize<WorkloadOrchestratorSettings>() ?? WorkloadSettingsDefaults.Initial();
        var providers = JsonSerializer.Deserialize<Dictionary<WorkloadProviderId, JsonElement>>(ProvidersJson)
            ?? new Dictionary<WorkloadProviderId, JsonElement>();
        return selection with { Providers = providers, ReconciliationPaused = reconciliationPaused };
    }
}
