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
using Reeve.Infrastructure.Plugins.Pools.Clients;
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
        IWorkloadApplicationService? applications = null, IPoolClientRoster? clients = null,
        IWorkloadInstanceRepository? workloads = null, IWorkloadOperationsService? workloadOperations = null)
    {
        if (workloadOperations is null)
        {
            workloadOperations = Substitute.For<IWorkloadOperationsService>();
            workloadOperations.RestartAsync(default, default)
                .ReturnsForAnyArgs(WorkloadOperationResult.Success(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.Deploying));
        }

        return new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock, registry ?? EmptyRegistry(),
            new FakePluginConfigView(), DeploymentCapabilities.All,
            Substitute.For<IPoolPlacements>(), new PoolFailures(),
            new FixedPartsPlacement(),
            applications ?? Substitute.For<IWorkloadApplicationService>(),
            Tokens,
            workloads ?? Substitute.For<IWorkloadInstanceRepository>(),
            workloadOperations, Substitute.For<IActiveWorkloadIntentProvider>(), () => clients ?? Reeve.Tests.Shared.NoPoolClients.Instance,
            new Reeve.Tests.Shared.RecordingPoolClusterErasure(), new Reeve.Infrastructure.Plugins.Pools.PoolDeleteLimit(Microsoft.Extensions.Options.Options.Create(new Reeve.Cluster.ClusterOptions()), TimeProvider.System),
            Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>(), TimeProvider.System, new Reeve.Infrastructure.Plugins.Pools.PoolMembershipReadings(), () => Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolSupervisors>(), new Reeve.Infrastructure.Plugins.Pools.Supervision.PoolEnsureSignal(), Reeve.Tests.Shared.NoPoolClients.RuntimeReader(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>.Instance);
    }

    public static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
}
