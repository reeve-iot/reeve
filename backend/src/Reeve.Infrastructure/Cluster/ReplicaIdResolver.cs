using Microsoft.Extensions.Configuration;

namespace Reeve.Infrastructure.Cluster;

public static class ReplicaIdResolver
{
    public const string EnvironmentKey = "REPLICA_ID";
    public const string WorkflowKey = "Workflow:Engine:ReplicaId";

    private static string? ResolveConfiguredReplicaId(string? environmentId, string? workflowId) =>
        FirstNonBlank(environmentId) ?? FirstNonBlank(workflowId);

    public static string Require(IConfiguration configuration) =>
        Require(configuration[EnvironmentKey], configuration[WorkflowKey]);

    public static string Require(string? environmentId, string? workflowId) =>
        ResolveConfiguredReplicaId(environmentId, workflowId)
        ?? throw new InvalidOperationException(
            $"A replica id is required: set {EnvironmentKey}, or {WorkflowKey} when {EnvironmentKey} is unset. "
            + "See docs/operations/running-multiple-replicas.md.");

    private static string? FirstNonBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
