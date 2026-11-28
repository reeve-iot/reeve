using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads.Update;

public sealed class ProtocolDeploymentPermitContributor : IDeploymentPermitContributor
{
    public DeploymentPermitContribution Contribute(DeploymentPermitFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var reasons = new List<DeploymentParkReason>();

        Add(reasons, facts, w => w.ProtocolFloorRaised, DeploymentParkReasonKind.ProtocolFloorRaise,
            "Protocol floor raised past the installed version: ", "; ",
            w => $"[{w.WorkloadId}] minSupported {w.ToProtocolMinSupported} > installed version {w.FromProtocolVersion}");

        Add(reasons, facts, w => w.ProtocolUnparseable, DeploymentParkReasonKind.UnparseableProtocol,
            "Unparseable protocol version — parking fail-closed rather than auto-applying: ", ", ",
            w => $"[{w.WorkloadId}]");

        Add(reasons, facts, w => w.ApiSchemaChanged, DeploymentParkReasonKind.ApiSchemaChange,
            "Module↔sidecar pair contract changed — the sidecar-first window would run a mixed pair: ", "; ",
            w => $"[{w.WorkloadId}] pair contract {w.FromApiSchema} → {w.ToApiSchema}");

        Add(reasons, facts, w => w.ApiSchemaUnparseable, DeploymentParkReasonKind.UnparseableApiSchema,
            "Unparseable apiSchema (pair contract) — parking fail-closed rather than auto-applying: ", ", ",
            w => $"[{w.WorkloadId}]");

        var adopted = facts.Workloads
            .Where(w => !w.IsAdded && string.IsNullOrWhiteSpace(w.FromApiSchema)
                && !string.IsNullOrWhiteSpace(w.ToApiSchema) && !w.ApiSchemaUnparseable)
            .Select(w => $"[{w.WorkloadId}] now declares a pair contract: apiSchema {w.ToApiSchema}")
            .ToList();

        return new DeploymentPermitContribution { ParkReasons = reasons, InformationalNotes = adopted };
    }

    public string? DescribeRefusal(
        DeploymentPermitDecision decision, DeploymentPermitFacts facts, string? installedVersion, string candidateVersion)
        => ProtocolFeasibilityMessage.DescribeRefusal(
            decision, facts, installedVersion, candidateVersion,
            WorkloadProtocolPolicy.BackendVersion, WorkloadProtocolPolicy.BackendMinSupported);

    private static void Add(
        List<DeploymentParkReason> reasons,
        DeploymentPermitFacts facts,
        Func<DeploymentPermitWorkloadFacts, bool> fired,
        DeploymentParkReasonKind kind,
        string prefix,
        string separator,
        Func<DeploymentPermitWorkloadFacts, string> describe)
    {
        var fields = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var w in facts.Workloads.Where(fired))
        {
            fields.Add(describe(w));
        }

        if (fields.Count == 0)
        {
            return;
        }

        reasons.Add(new DeploymentParkReason
        {
            Kind = kind,
            Detail = prefix + string.Join(separator, fields),
            Fields = fields.ToList(),
        });
    }
}
