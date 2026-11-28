using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadSettingsSubmission
{
    public static WorkloadOrchestratorSettings Prepare(
        IWorkloadOrchestratorSettingsRules rules, WorkloadOrchestratorSettings submitted, WorkloadOrchestratorSettings stored)
        => Resolve(rules, GatewayUrlsInDocument.Carry(submitted, stored), stored);

    public static WorkloadOrchestratorSettings Resolve(
        IWorkloadOrchestratorSettingsRules rules, WorkloadOrchestratorSettings submitted, WorkloadOrchestratorSettings stored)
    {
        var resolved = rules.ResolveMasked(submitted, stored);
        var problems = rules.Validate(ChangedParts(submitted, resolved, stored));
        if (problems.Count > 0)
        {
            throw new WorkloadOrchestratorSettingsValidationException(string.Join(" ", problems.Select(problem => problem.Message)));
        }

        return resolved;
    }

    private static WorkloadOrchestratorSettings ChangedParts(
        WorkloadOrchestratorSettings submitted, WorkloadOrchestratorSettings resolved, WorkloadOrchestratorSettings stored)
    {
        var selectionChanged = resolved.Provider != stored.Provider
            || !SameValue(resolved.Mirrors, stored.Mirrors);
        return new WorkloadOrchestratorSettings
        {
            Provider = selectionChanged ? resolved.Provider : null,
            Mirrors = selectionChanged ? resolved.Mirrors : [],
            Providers = resolved.Providers
                .Where(pair => !Same(submitted.Entry(pair.Key), stored.Entry(pair.Key)))
                .ToDictionary(pair => pair.Key, pair => pair.Value),
        };
    }

    private static bool Same(JsonElement left, JsonElement right) =>
        left.ValueKind is not JsonValueKind.Undefined
        && right.ValueKind is not JsonValueKind.Undefined
        && JsonNode.DeepEquals(JsonNode.Parse(left.GetRawText()), JsonNode.Parse(right.GetRawText()));

    private static bool SameValue<T>(T left, T right) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left), JsonSerializer.SerializeToNode(right));
}
