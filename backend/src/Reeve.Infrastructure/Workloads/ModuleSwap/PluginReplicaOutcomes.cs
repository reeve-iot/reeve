using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public sealed class PluginReplicaOutcomes(
    IPluginRollCensus census,
    IModuleSwapCoordinator coordinator,
    PluginRuntimeRecords records,
    ReplicaProcessIdentity process,
    WorkflowBlockRegistry registry) : IPluginBlockTypeIds
{
    public async Task<IReadOnlySet<string>> ReadAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var ids = registry.OwnedBy(pluginTypeId).Select(factory => factory.BlockTypeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (records.Read(pluginTypeId).Retirement is { } own)
            ids.UnionWith(own.BlockTypeIds);

        IReadOnlyList<RollCensusMember> members;
        try
        {
            members = await census.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ids;
        }

        var self = process.Local.ReplicaId;
        foreach (var member in members)
        {
            if (!string.Equals(member.ReplicaId, self, StringComparison.Ordinal)
                && coordinator.ReadReport(member.ReplicaId, pluginTypeId, member.Incarnation)?.Retirement is { } peer)
                ids.UnionWith(peer.BlockTypeIds);
        }

        return ids;
    }

    public async Task<PluginReplicaOutcomesResponse> ReadOutcomesAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var self = process.Local.ReplicaId;
        var own = records.Read(pluginTypeId);
        var serving = new PluginReplicaOutcomeResponse(self, IsServing: true, Reported: true)
        {
            Update = UpdateOf(own.Blocks),
            Uninstall = UninstallOf(own.Retirement is { } retirement ? BlockRetirementReport.Of(retirement) : null),
        };

        IReadOnlyList<RollCensusMember> members;
        try
        {
            members = await census.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new PluginReplicaOutcomesResponse(pluginTypeId, [serving]) { CensusFault = exception.Message };
        }

        var peers = members
            .Where(member => !string.Equals(member.ReplicaId, self, StringComparison.Ordinal))
            .Select(member => PeerOf(member, pluginTypeId));
        return new PluginReplicaOutcomesResponse(
            pluginTypeId, [.. peers.Append(serving).OrderBy(row => row.ReplicaId, StringComparer.Ordinal)]);
    }

    private PluginReplicaOutcomeResponse PeerOf(RollCensusMember member, string pluginTypeId) =>
        coordinator.ReadReport(member.ReplicaId, pluginTypeId, member.Incarnation) is { } report
            ? new PluginReplicaOutcomeResponse(member.ReplicaId, IsServing: false, Reported: true)
            {
                Update = UpdateOf(report.Blocks),
                Uninstall = UninstallOf(report.Retirement),
            }
            : new PluginReplicaOutcomeResponse(member.ReplicaId, IsServing: false, Reported: false);

    private static PluginReplicaBlockUpdateResponse? UpdateOf(BlockSwapOutcome? outcome) =>
        outcome is null ? null : new(outcome.Version, WireName(outcome.Result.ToString()), outcome.Reason, outcome.Refused);

    private static PluginReplicaBlockUninstallResponse? UninstallOf(BlockRetirementReport? report) =>
        report is null ? null : new(WireName(report.Result.ToString()), report.RunCount, report.Reason);

    private static string WireName(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
