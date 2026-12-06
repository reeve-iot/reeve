using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceGrantSweepTests : PluginInstanceManagerExitTestBase
{
    private readonly MutableGrantStore store = new();
    private readonly PluginHostServicesFactory realFactory;
    private int starts;
    private bool failResolution;

    public PluginInstanceGrantSweepTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAuditWriter>());
        var provider = services.BuildServiceProvider();

        var wiring = Substitute.For<ISubFacadeWiring>();
        wiring.Wire(
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<PluginDeviceTypeScope>(),
                Arg.Any<PluginEgressScope>(),
                Arg.Any<PluginHostServicesContext>())
            .Returns(new Dictionary<Type, object>());

        realFactory = new PluginHostServicesFactory(
            grantStore: store,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "replica-A", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        _hostServices.CreateAsync(default!, default).ReturnsForAnyArgs(call =>
            realFactory.CreateAsync(call.ArgAt<PluginHostServicesContext>(0), call.ArgAt<CancellationToken>(1)));
    }

    private PluginInstanceManager Manager()
    {
        var manager = NewManager(new StubFactory
        {
            Requested = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
            Plugin = new StubPlugin { OnStart = _ => Interlocked.Increment(ref starts) },
        });
        _records.MarkBootFinished();
        return manager;
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services) =>
        new ResolverFailureScopeFactory(base.ScopeFactory(services), () => failResolution);

    private static RunningPluginGrant GrantOf(PluginInstanceManager manager, Guid instanceId) =>
        ((IRunningPluginGrants)manager).RunningGrants().Single(grant => grant.InstanceId == instanceId);

    private static PluginEffectiveGrant Current(PluginInstanceManager manager, Guid instanceId, MutableGrantStore store)
    {
        var snapshot = GrantOf(manager, instanceId).Grant;
        return PluginEffectiveGrant.Resolve(snapshot.RepositoryId, snapshot.Requested, store.Row);
    }

    [Fact]
    public async Task A_started_instance_reports_the_grant_its_facade_was_wired_with()
    {
        store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        var manager = Manager();

        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        var running = ((IRunningPluginGrants)manager).RunningGrants();
        running.Should().ContainSingle();
        running[0].InstanceId.Should().Be(_instanceId);
        running[0].Grant.PluginTypeId.Should().Be(TypeId);
        running[0].Grant.Effective.Codes.Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_failed_start_resolution_recovers_through_the_manager_reload_path_even_when_the_resolved_grant_is_empty()
    {
        var manager = NewManager(new StubFactory
        {
            Requested = [],
            Plugin = new StubPlugin { OnStart = _ => Interlocked.Increment(ref starts) },
        });
        _records.MarkBootFinished();
        failResolution = true;

        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        GrantOf(manager, _instanceId).Grant.IsProvisional.Should().BeTrue();
        GrantOf(manager, _instanceId).Grant.Effective.Codes.Should().BeEmpty();
        failResolution = false;
        var reconciler = new PluginGrantReconciler(
            (IRunningPluginGrants)manager, new NoArmedTriggers(),
            Reeve.Infrastructure.Tests.Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);

        var reloaded = await reconciler.ReconcileAsync(store, CancellationToken.None);
        await manager.SettledAsync(_instanceId);

        reloaded.Should().Be(1);
        starts.Should().Be(2);
        GrantOf(manager, _instanceId).Grant.IsProvisional.Should().BeFalse();
        GrantOf(manager, _instanceId).Grant.Effective.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_for_the_grant_the_instance_already_holds_does_nothing()
    {
        store.Codes = [PluginPermissions.DevicesRead];
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        var first = manager.GetPlugin(_instanceId);

        ((IRunningPluginGrants)manager)
            .TryRequestReloadForGrant(_instanceId, Current(manager, _instanceId, store), out var completion);

        (await completion).Result.Should().BeOfType<CallResult.NotApplicable>();
        starts.Should().Be(1);
        manager.GetPlugin(_instanceId).Should().BeSameAs(first, "the instance already holds the grant");
    }

    [Fact]
    public async Task A_reload_for_a_different_grant_brings_the_instance_onto_the_row()
    {
        store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        store.Codes = [PluginPermissions.HttpOutbound];
        var scheduled = ((IRunningPluginGrants)manager)
            .TryRequestReloadForGrant(_instanceId, Current(manager, _instanceId, store), out var completion);

        scheduled.Should().BeTrue();
        (await completion).Result.Should().BeOfType<CallResult.Ok>();
        starts.Should().Be(2);
        GrantOf(manager, _instanceId).Grant.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_stopped_instance_reports_no_grant()
    {
        store.Codes = [PluginPermissions.DevicesRead];
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        await manager.StopInstanceAsync(_instanceId, CancellationToken.None);

        ((IRunningPluginGrants)manager).RunningGrants().Should().BeEmpty();
    }

    [Fact]
    public async Task A_pass_over_the_grants_reloads_an_instance_the_row_no_longer_agrees_with()
    {
        store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        var manager = Manager();
        await manager.StartInstanceAsync(_instanceId, CancellationToken.None);

        var reconciler = new PluginGrantReconciler(
            (IRunningPluginGrants)manager, new NoArmedTriggers(),
            Reeve.Infrastructure.Tests.Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);

        (await reconciler.ReconcileAsync(store, CancellationToken.None)).Should().Be(0);
        starts.Should().Be(1, "the row still matches the snapshot the facade was wired with");

        store.Codes = [PluginPermissions.HttpOutbound];

        (await reconciler.ReconcileAsync(store, CancellationToken.None)).Should().Be(1);
        await manager.SettledAsync(_instanceId);
        starts.Should().Be(2, "the pass brings the instance onto the row");
        GrantOf(manager, _instanceId).Grant.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.HttpOutbound]);
    }

    private sealed class NoArmedTriggers : IArmedTriggerGrants
    {
        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];

        public void RequestRearm(ArmedTriggerGrant seen)
        {
        }
    }

    private sealed class MutableGrantStore : IPluginGrantStore
    {
        public IReadOnlyCollection<string> Codes = Array.Empty<string>();
        public IReadOnlyCollection<string> Types = Array.Empty<string>();
        public IReadOnlyCollection<string> Hosts = Array.Empty<string>();

        public (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts) Row =>
            (Codes, Types, Hosts);

        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<
                (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
                 IReadOnlyCollection<string> Hosts)?>(Row);
    }

    private sealed class ResolverFailureScopeFactory(IServiceScopeFactory inner, Func<bool> fail) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new ResolverFailureScope(inner.CreateScope(), this, fail());

        private static bool InsideResolver() =>
            new System.Diagnostics.StackTrace().GetFrames().Any(frame =>
                frame.GetMethod() is { } method
                && (method.Name == "ResolveRequestedAsync"
                    || method.DeclaringType?.Name.Contains("ResolveRequestedAsync", StringComparison.Ordinal) == true));

        private static object? GetService(IServiceScope scope, Type serviceType, bool shouldFail)
        {
            if (shouldFail && serviceType == typeof(Reeve.Infrastructure.Persistence.ReeveDbContext) && InsideResolver())
                throw new InvalidOperationException("requested-permissions resolver unavailable");
            return scope.ServiceProvider.GetService(serviceType);
        }

        private sealed class ResolverFailureScope(IServiceScope innerScope, ResolverFailureScopeFactory owner, bool shouldFail)
            : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new ResolverFailureProvider(innerScope, owner, shouldFail);
            public void Dispose() => innerScope.Dispose();
        }

        private sealed class ResolverFailureProvider(IServiceScope innerScope, ResolverFailureScopeFactory owner, bool shouldFail)
            : IServiceProvider
        {
            public object? GetService(Type serviceType) => ResolverFailureScopeFactory.GetService(innerScope, serviceType, shouldFail);
        }
    }
}
