using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class TriggerGrantRearmBoundTests : PluginInstanceManagerExitTestBase
{
    private const string GrantTypeId = "grant-scoped";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-27T10:00:00Z");

    private static readonly PluginManifestPermissions Requested = new(
        [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>());

    [Fact]
    public async Task A_revoked_grant_re_arms_the_armed_trigger_on_the_next_pass()
    {
        var triggerId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        _db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Trigger grant re-arm", null, "{}", null, null, true, userId, Now);
        _db.SeedWorkflow(workflow);
        var automationId = Guid.NewGuid();
        _db.Automations.Add(new Automation(
            automationId, "Porch", null, workflow.Id, "{}", true, false, userId, Now));
        _db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automationId, GrantTypeId, "{}", true, Now));
        await _db.SaveChangesAsync();

        var scopes = ScopeFactoryOverDatabase();
        var store = new MutableGrantStore { Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound] };
        var factory = new GrantScopedFactory(store, Requested);
        var reloader = TestTriggerSync.Reloader();
        var dispatcher = TestTriggerRunDispatcher.Unstarted();
        var runner = new TriggerSyncRunner(
            scopes, new TriggerPluginRegistry([factory], []), Substitute.For<IWorkflowEngine>(), reloader,
            new SafeModeState(false, null), NullLogger<TriggerSyncRunner>.Instance, dispatcher,
            TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        using var stop = new CancellationTokenSource();
        var lane = Task.Run(() => runner.RunSyncLoopAsync(TriggerLoop.Leader, TimeSpan.FromHours(1), stop.Token));
        (await WaitUntilAsync(() => factory.Created.Count == 1))
            .Should().BeTrue("the lane's first cycle arms the seeded trigger");

        var manager = NewManager();
        _records.MarkBootFinished();

        var reconciler = new PluginGrantReconciler(
            (IRunningPluginGrants)manager, (IArmedTriggerGrants)runner,
            Reeve.Infrastructure.Tests.Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);

        await reconciler.ReconcileAsync(store, CancellationToken.None);

        store.Codes = [];

        factory.Created.Should().ContainSingle("nothing else may have re-armed it");
        factory.Created[0].IsRunning.Should().BeTrue();

        await reconciler.ReconcileAsync(store, CancellationToken.None);
        (await WaitUntilAsync(() => ((IArmedTriggerGrants)runner).ArmedGrants() is [{ } armed] && armed.Grant.Effective.Codes.Count == 0))
            .Should().BeTrue("the pass flags the trigger and its own lane re-arms it onto the row");

        factory.Created.Should().HaveCount(2);
        factory.Created[0].IsRunning.Should().BeFalse("the proxy wired with the revoked grant is stopped");
        factory.Created[1].IsRunning.Should().BeTrue();

        await stop.CancelAsync();
        await lane.WaitAsync(TimeSpan.FromSeconds(5));
        dispatcher.Dispose();
    }

    private IServiceScopeFactory ScopeFactoryOverDatabase()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        return condition();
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

    private sealed class GrantScopedFactory(MutableGrantStore store, PluginManifestPermissions requested)
        : ITriggerPluginFactory
    {
        private readonly List<GrantScopedPlugin> _created = [];

        public List<GrantScopedPlugin> Created
        {
            get { lock (_created) return [.. _created]; }
        }

        public string TriggerTypeId => GrantTypeId;
        public string DisplayName => GrantTypeId;
        public string Description => GrantTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        {
            var plugin = new GrantScopedPlugin(store, requested);
            lock (_created) _created.Add(plugin);
            return plugin;
        }
    }

    private sealed class GrantScopedPlugin(MutableGrantStore store, PluginManifestPermissions requested)
        : ITriggerPlugin, IGrantScopedPlugin
    {
        private PluginGrantSnapshot? _grant;

        public bool IsRunning { get; private set; }

        PluginGrantSnapshot? IGrantScopedPlugin.GrantSnapshot => _grant;

        void IGrantScopedPlugin.BuildOn(Reeve.Cluster.IGeneration? builtOn)
        {
        }

        public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            var row = await store.LoadAsync(PluginGrant.BundledRepositoryId, GrantTypeId, cancellationToken);
            _grant = new PluginGrantSnapshot(
                GrantTypeId, PluginGrant.BundledRepositoryId, requested,
                PluginEffectiveGrant.Resolve(PluginGrant.BundledRepositoryId, requested, row));
            IsRunning = true;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _grant = null;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
