using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

internal static class PoolServiceRig
{
    public static readonly PoolTokenProtector Tokens = new(new EphemeralDataProtectionProvider());

    public static PluginPoolService Create(
        ReeveDbContext db, ISystemClock clock, PluginRegistry? registry = null,
        IWorkloadApplicationService? applications = null, IExternalPoolSessions? sessions = null,
        IWorkloadInstanceRepository? workloads = null, IWorkloadOperationsService? workloadOperations = null)
    {
        var directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
        if (workloadOperations is null)
        {
            workloadOperations = Substitute.For<IWorkloadOperationsService>();
            workloadOperations.RestartAsync(default, default)
                .ReturnsForAnyArgs(WorkloadOperationResult.Success(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.Deploying));
        }

        return new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock, registry ?? EmptyRegistry(),
            directory, Substitute.For<IConfigView<PluginTypeState>>(), DeploymentCapabilities.All, directory,
            sessions ?? Substitute.For<IExternalPoolSessions>(), Substitute.For<IOwnershipCoordinationMode>(),
            Substitute.For<IPoolPlacements>(), new PoolFailures(),
            new ReplicaIdentity("replica-A"),
            () => Substitute.For<Reeve.Application.ReplicaStatus.IPoolHostTable>(),
            () => Substitute.For<IPoolHostRefusals>(),
            () => NoAssignmentForward.Instance,
            new FixedPartsPlacement(),
            applications ?? Substitute.For<IWorkloadApplicationService>(),
            Tokens,
            workloads ?? Substitute.For<IWorkloadInstanceRepository>(),
            workloadOperations, Substitute.For<IActiveWorkloadIntentProvider>(), () => Reeve.Tests.Shared.NoPoolClients.Instance);
    }

    public static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
}
