using System.Globalization;
using System.Text;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Workloads.Update;

internal static class ProtocolFeasibilityMessage
{
    public static string? DescribeRefusal(
        DeploymentPermitDecision decision,
        DeploymentPermitFacts facts,
        string? installedVersion,
        string candidateVersion,
        string? backendProtocolVersion,
        string? backendProtocolMinSupported)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(facts);

        var blocking = decision.FeasibilityReasons;
        if (blocking.Count == 0)
        {
            return null;
        }

        var from = string.IsNullOrWhiteSpace(installedVersion) ? "(adopted)" : installedVersion;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Update {from} → {candidateVersion} cannot succeed as declared and was refused before any workload was applied.");

        var raised = facts.Workloads
            .Where(w => w.ProtocolFloorRaised)
            .Select(w => (Workload: w, Axes: w))
            .ToList();
        foreach (var (w, axes) in raised)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" Workload '{w.WorkloadId}': installed {from} declares protocol {{version {axes.FromProtocolVersion}, minSupported {axes.FromProtocolMinSupported}}}, "
                + $"candidate {candidateVersion} declares protocol {{version {axes.ToProtocolVersion}, minSupported {axes.ToProtocolMinSupported}}} — "
                + $"the candidate's minSupported {axes.ToProtocolMinSupported} is above the installed release's version {axes.FromProtocolVersion}.");
        }

        if (raised.Count > 0)
        {
            var backendRange = backendProtocolVersion is null || backendProtocolMinSupported is null
                ? "this backend"
                : $"this backend, which speaks protocol {{version {backendProtocolVersion}, minSupported {backendProtocolMinSupported}}}";

            sb.Append(CultureInfo.InvariantCulture,
                $" Raising protocol.version declares a new dialect and is supported; raising protocol.minSupported declares that the sidecar"
                + $" REJECTS every peer below it — including {backendRange}. The new sidecar would deploy, fail the health gate on protocol"
                + $" compatibility and roll back, so nothing was deployed.");

            var lowestRaisedFloor = raised
                .Select(r => r.Axes.FromProtocolVersion)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            var ceiling = lowestRaisedFloor ?? backendProtocolVersion;
            if (ceiling is null)
            {
                sb.Append(" Install a release whose protocol.minSupported does not rise above the installed release's protocol.version,");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $" Install a release whose protocol.minSupported stays at or below {ceiling},");
            }
            sb.Append(
                " or upgrade Reeve to a backend that speaks the candidate's protocol. Approving the update cannot change this:"
                + " it is a compatibility fact, not a consent question.");
        }

        foreach (var reason in blocking.Where(r => r.Kind != DeploymentParkReasonKind.ProtocolFloorRaise))
        {
            sb.Append(CultureInfo.InvariantCulture, $" {reason.Detail}");
        }

        return sb.ToString();
    }
}
