using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class AlertSubscriberGrantRebuildBoundTests : PluginInstanceManagerExitTestBase
{
    private const string GrantTypeId = "GrantScoped";

    private static readonly PluginManifestPermissions Requested = new(
        [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>());

    [Fact]
    public async Task A_revoked_grant_reaches_the_alert_subscriber_on_the_next_pass()
    {
        RecordingSubscriber.Reset();

        var store = new MutableGrantStore { Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound] };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        services.AddSingleton<IPluginHostServicesFactory>(FactoryOver(store));
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        services.AddSingleton(systemUsers);
        using var provider = services.BuildServiceProvider();

        var bus = new SystemAlertBus(
            [], NullLogger<SystemAlertBus>.Instance, provider, null, new InProcessSubscribers(provider));
        await bus.ReplaceOwnedAsync(
            GrantTypeId,
            [InProcessSubscribers.Entry(typeof(RecordingSubscriber), GrantTypeId, Requested)],
            RegistryCommits.Immediate,
            CancellationToken.None);

        var manager = NewManager();
        _records.MarkBootFinished();

        var reconciler = new PluginGrantReconciler(
            (IRunningPluginGrants)manager, new NoArmedTriggers(), bus,
            NullLogger<PluginGrantReconciler>.Instance);

        await bus.PublishAsync(Alert("before-first-pass"));
        RecordingSubscriber.CodesFor("before-first-pass").Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);

        await reconciler.ReconcileAsync(store, CancellationToken.None);

        store.Codes = [];

        await bus.PublishAsync(Alert("still-on-the-old-grant"));
        RecordingSubscriber.CodesFor("still-on-the-old-grant").Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
            "nothing else may have rebuilt it");

        await reconciler.ReconcileAsync(store, CancellationToken.None);

        await bus.PublishAsync(Alert("on-the-row"));
        RecordingSubscriber.CodesFor("on-the-row").Should().BeEmpty(
            "the pass rebuilt the subscriber onto the row it read");
    }

    private static RepairsIssueRaisedEvent Alert(string code) => new(
        IssueId: Guid.NewGuid(),
        PluginInstanceId: Guid.NewGuid(),
        Code: code,
        Severity: "Error",
        Message: "Something went wrong.",
        FixHint: null,
        RepairFlowId: null,
        RaisedAtUtc: DateTimeOffset.UtcNow);

    private static PluginHostServicesFactory FactoryOver(MutableGrantStore store)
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

        return new PluginHostServicesFactory(
            grantStore: store,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "replica-A", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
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
            IReadOnlyCollection<string> Hosts) Row => (Codes, Types, Hosts);

        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<
                (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
                 IReadOnlyCollection<string> Hosts)?>(Row);
    }

    private sealed class RecordingSubscriber(IPluginHostServices host) : ISystemAlertSubscriber
    {
        private static readonly List<string> Codes = new();
        private static readonly List<IReadOnlyCollection<string>> Granted = new();
        private static readonly object Lock = new();

        public static void Reset()
        {
            lock (Lock)
            {
                Codes.Clear();
                Granted.Clear();
            }
        }

        public static IReadOnlyCollection<string> CodesFor(string code)
        {
            lock (Lock)
            {
                var index = Codes.IndexOf(code);
                return index < 0 ? [] : Granted[index];
            }
        }

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            lock (Lock)
            {
                Codes.Add(alert.Code);
                Granted.Add(host.GrantedPermissions);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InProcessSubscribers(IServiceProvider root) : Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledAlertSubscribers
    {
        private static readonly Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsOwner Owner = new(
            GrantTypeId, "in-process.dll", "1.0.0", PluginManifestPermissions.Empty,
            new Reeve.PluginHost.Protocol.Plugins.PluginDeclaration(
                Reeve.PluginHost.Protocol.Plugins.Declarations.PluginDeclarationSchema.Current, null,
                new Reeve.PluginHost.Protocol.Plugins.PluginPartsDescriptor([], [], [])));

        public static PluginAlertSubscriberType Entry(Type type, string owner, PluginManifestPermissions requested) =>
            new(type, owner, requested) { Pooled = Owner };

        public ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) =>
            (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(new HostOnly(hostServices, root), entry.Type);

        private sealed class HostOnly(IPluginHostServices host, IServiceProvider root) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(IPluginHostServices))
                    return host;
                if (serviceType == typeof(Microsoft.Extensions.Logging.ILoggerFactory))
                    return root.GetService(typeof(Microsoft.Extensions.Logging.ILoggerFactory));
                if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Logging.ILogger<>))
                    return root.GetService(serviceType);
                return null;
            }
        }
    }
}
