using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Utility;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Core;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginTypeStateReconcilerConstructionTests
{
    [Fact]
    public void The_generation_store_can_be_built_from_every_declared_reconciler_although_the_deferred_work_needs_the_generations()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new ClusterOptions()));
        services.AddSingleton<ReconcileDbContextFactory>();
        services.AddSingleton<PluginDeviceOwnershipIndex>();
        services.AddSingleton<InstalledDeviceState>();
        services.AddSingleton<DeltaUsageMeterIndex>();
        services.AddLogging();
        services.AddSingleton(Options.Create(new SsrfGuardOptions()));
        services.AddSingleton<EgressAllowlistProvider>();
        services.AddSingleton<Reeve.Application.Configuration.IManagedFeatures>(Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None);
        services.AddSingleton<HomeConfigProvider>();
        services.AddSingleton(Substitute.For<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>());
        services.AddSingleton(Substitute.For<IKnownSecretRegistry>());
        services.AddSingleton(sp => new Reeve.Infrastructure.Integrations.OidcSettingsResolver(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            sp.GetRequiredService<IKnownSecretRegistry>()));
        services.AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.Workloads.HostSettings.IWorkloadSettingsRefresh>());
        services.AddSingleton(Substitute.For<IWorkloadOrchestratorSettingsChanges>());
        services.AddSingleton<MatterBridgeStateSignal>();
        services.AddSingleton(new Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotIssues(Substitute.For<Reeve.Infrastructure.Configuration.Managed.IManagedConfigurationReporter>()));
        services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddSingleton<ObjectStorageProviderCatalog>();
        services.AddSingleton<DeviceAccessChangeSource>();
        services.AddSingleton(Substitute.For<IAdminPermissionRecheckNotifier>());
        foreach (var declared in ReeveReconcilers.Declared)
            services.AddSingleton(typeof(IReconciler), declared);
        services.AddSingleton<IPluginTypeCatchUp>(sp => new CatchUpNeeding(sp.GetRequiredService<IClusterGenerations>()));
        var building = 0;
        services.AddSingleton(sp =>
        {
            if (building++ > 0)
                throw new InvalidOperationException("The store was asked for while it was being built.");
            try
            {
                _ = sp.GetServices<IReconciler>().Select(reconciler => reconciler.AggregateType).ToList();
                return Substitute.For<IClusterGenerations>();
            }
            finally
            {
                building--;
            }
        });
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var generations = () => provider.GetRequiredService<IClusterGenerations>();

        generations.Should().NotThrow();
        provider.GetServices<IReconciler>().Select(reconciler => reconciler.GetType())
            .Should().BeEquivalentTo(ReeveReconcilers.Declared);
    }

    private sealed class CatchUpNeeding(IClusterGenerations generations) : IPluginTypeCatchUp
    {
        public IClusterGenerations Generations { get; } = generations;

        public Task<bool> RunAsync(PluginConfig config, CancellationToken superseded) => Task.FromResult(true);
    }
}
