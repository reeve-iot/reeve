using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal static class RemoteRoster
{
    public const string Self = "reeve-0";

    public static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    public static HostedInstanceStatus Instance(
        Guid? id = null,
        long incarnation = 3,
        string? typeId = "pool-fixture",
        string[]? contracts = null,
        bool? httpEndpoints = true,
        string? discovery = null,
        string? onboardingKind = null,
        string? onboardingName = null,
        string? version = null,
        string? loadedSha = null,
        string? pendingSha = null) =>
        new(id ?? Guid.NewGuid(), incarnation, typeId, contracts ?? [Reeve.PluginHost.Protocol.Plugins.InstanceContracts.Input], discovery, onboardingKind, onboardingName, version, httpEndpoints, loadedSha, pendingSha);

    public static HostedPoolStatus Pool(string poolId, Guid? replica = null, DateTimeOffset? since = null, params HostedInstanceStatus[] instances) =>
        new(poolId, replica ?? Guid.NewGuid(), since ?? Now.AddMinutes(-5), "build-1", instances);

    public static ReplicaStatusReport Report(string replicaId, Guid? processId, params HostedPoolStatus[] pools) =>
        new(replicaId, "7.5.0", Now.AddHours(-1), false, null, true, [], [], true, [], null, null, Now, [], processId, HostedPools: pools);

    public static ReplicaRoster Of(params ReplicaStatusReport[] hosts) => Of([], hosts);

    public static ReplicaRoster Of(string[] membersWithoutReport, params ReplicaStatusReport[] hosts) =>
        ReplicaRoster.Compose(
            Self,
            true,
            [],
            [.. hosts.Select(report => new ReplicaMember(report.ReplicaId, "7.5.0", Now)), .. membersWithoutReport.Select(id => new ReplicaMember(id, "7.5.0", Now)), new ReplicaMember(Self, "7.5.0", Now)],
            hosts.ToDictionary(report => report.ReplicaId, StringComparer.Ordinal),
            Now,
            TimeSpan.FromMinutes(10),
            leaseLive: hosts.Select(report => report.ReplicaId).ToHashSet(StringComparer.Ordinal),
            agreeing: null,
            hostCounted: hosts.Select(report => report.ReplicaId).ToHashSet(StringComparer.Ordinal));
}
