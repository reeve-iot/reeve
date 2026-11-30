using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using Reeve.Application.Workflows;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerGrantBackstopTests : IAsyncLifetime
{
    private const string TypeId = "GrantScoped";
    private const string OtherTypeId = "other.type";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-27T10:00:00Z");

    private static readonly PluginManifestPermissions Requested = new(
        [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>());

    private readonly ReeveDbContext _db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"trigger-grant-backstop-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly MutableGrantStore _store = new();
    private readonly FakeGenerationStore _generations = new();
    private readonly TriggerRunDispatcher _dispatcher = TestTriggerRunDispatcher.Unstarted();
    private readonly Guid _automationId = Guid.NewGuid();
    private readonly Guid _triggerId = Guid.NewGuid();
    private AutomationTriggerReloader _reloader = null!;
    private GrantScopedFactory _factory = null!;
    private TriggerSyncRunner _runner = null!;
    private PluginGrantReconciler _reconciler = null!;

    public async ValueTask InitializeAsync()
    {
        _db.Automations.Add(new Automation(
            _automationId, "Porch", null, Guid.NewGuid(), "{}", true, false, Guid.NewGuid(), Now));
        _db.AutomationTriggers.Add(new AutomationTrigger(_triggerId, _automationId, TypeId, "{}", true, Now));
        await _db.SaveChangesAsync();

        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(_db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);

        _factory = new GrantScopedFactory(_store, Requested);
        _reloader = TestTriggerSync.Reloader();
        _runner = new TriggerSyncRunner(
            scopes, new TriggerPluginRegistry([_factory], []), Substitute.For<IWorkflowEngine>(), _reloader,
            new SafeModeState(false, null), NullLogger<TriggerSyncRunner>.Instance, _dispatcher,
            TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(), new PluginGenerationGuard(_generations, Substitute.For<IClusterScopeAccessor>()), TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving());

        _reconciler = new PluginGrantReconciler(
            NoRunningInstances.Instance, (IArmedTriggerGrants)_runner,
            Reeve.Infrastructure.Tests.Plugins.NoAlertSubscriberGrants.Instance, NullLogger<PluginGrantReconciler>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _dispatcher.Dispose();
        await _db.DisposeAsync();
    }

    private IReadOnlyList<ArmedTriggerGrant> Armed() => ((IArmedTriggerGrants)_runner).ArmedGrants();

    [Fact]
    public async Task A_revoked_grant_re_arms_the_trigger_on_the_next_cycle_with_no_hint()
    {
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        await _runner.RunCycleAsync(CancellationToken.None);

        _store.Codes = [];
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1,
            "the armed trigger no longer agrees with the row, so the sweep asks its own lane to re-arm it");

        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().HaveCount(2);
        _factory.Created[0].IsRunning.Should().BeFalse("the plugin wired with the revoked grant is stopped");
        _factory.Created[1].IsRunning.Should().BeTrue();
        Armed().Should().ContainSingle().Which.Grant.Effective.Codes.Should().BeEmpty(
            "the new arm reports the grant the row now holds");
    }

    [Fact]
    public async Task An_unchanged_grant_keeps_the_arm()
    {
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        await _runner.RunCycleAsync(CancellationToken.None);
        var armed = _factory.Created.Single();

        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(0,
            "an unchanged row asks for nothing");

        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().ContainSingle().Which.Should().BeSameAs(armed,
            "a re-arm of the trigger would have built a second plugin");
        armed.IsRunning.Should().BeTrue();
        Armed().Should().ContainSingle().Which.Grant.Should().BeSameAs(
            ((IGrantScopedPlugin)armed).GrantSnapshot, "an unchanged row leaves the arm exactly as it was");
    }

    [Fact]
    public async Task A_widened_grant_re_arms_too()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1,
            "an addition moves the facade as much as a removal does");

        await _runner.RunCycleAsync(CancellationToken.None);

        Armed().Should().ContainSingle().Which.Grant.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_re_arm_that_fails_leaves_nothing_armed_and_the_next_cycle_arms_it_on_the_row()
    {
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        await _runner.RunCycleAsync(CancellationToken.None);
        var first = _factory.Created.Single();

        _factory.ThrowOnStart = true;
        _store.Codes = [PluginPermissions.HttpOutbound];
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1);

        await _runner.RunCycleAsync(CancellationToken.None);

        first.IsRunning.Should().BeFalse("the old plugin is stopped before the new start is attempted");
        _factory.Created[1].IsDisposed.Should().BeTrue("a start that threw must not leak the plugin it built");
        Armed().Should().BeEmpty("a start that threw reports no grant");
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(0,
            "nothing is armed, so there is nothing left to flag");

        _factory.ThrowOnStart = false;
        await _runner.RunCycleAsync(CancellationToken.None);

        Armed().Should().ContainSingle().Which.Grant.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_pass_whose_row_cannot_be_read_keeps_the_arm()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        _store.Throws = true;
        var pass = async () => await _reconciler.ReconcileAsync(_store, CancellationToken.None);

        await pass.Should().ThrowAsync<InvalidOperationException>();

        var armed = _factory.Created.Single();
        armed.IsRunning.Should().BeTrue("the arm stays until the database answers");
        Armed().Should().ContainSingle().Which.Grant.Should().BeSameAs(
            ((IGrantScopedPlugin)armed).GrantSnapshot, "a row that could not be read is not a moved row");
    }

    [Fact]
    public async Task A_stopped_trigger_reports_no_grant()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        _db.AutomationTriggers.Single(t => t.Id == _triggerId).SetEnabled(false);
        await _db.SaveChangesAsync();
        await _runner.RunCycleAsync(CancellationToken.None);

        Armed().Should().BeEmpty("a trigger that is no longer armed reports nothing for a sweep to compare");
    }

    [Fact]
    public async Task Two_passes_that_both_saw_the_stale_arm_re_arm_it_once()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        _store.Codes = [];
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1);
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1,
            "the arm has not moved yet, so the second pass sees the same stale one");

        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().HaveCount(2, "one real grant change is one re-arm, however many passes saw it");
        _factory.Created[1].IsRunning.Should().BeTrue();
        Armed().Should().ContainSingle().Which.Grant.Should().BeSameAs(
            ((IGrantScopedPlugin)_factory.Created[1]).GrantSnapshot);
    }

    [Fact]
    public async Task A_pass_that_read_the_arm_before_it_was_re_armed_does_not_re_arm_it_again()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.BlockNextLoad = held;
        _store.LoadEntered = entered;
        var pass = Task.Run(() => _reconciler.ReconcileAsync(_store, CancellationToken.None));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        _store.Codes = [];
        _reloader.RequestTypeRestartHere(TypeId);
        await _runner.RunCycleAsync(CancellationToken.None);
        var rearmed = _factory.Created[1];

        held.SetResult();
        (await pass).Should().Be(1, "the pass read the arm before that rebuild and still flags it");

        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().HaveCount(2, "the request named an arm the rebuild had already replaced");
        rearmed.IsRunning.Should().BeTrue("the arm that replaced it is the one that stays");
        Armed().Should().ContainSingle().Which.Grant.Should().BeSameAs(
            ((IGrantScopedPlugin)rearmed).GrantSnapshot);
    }

    [Fact]
    public async Task A_feed_lane_cycle_does_not_take_a_re_arm_request()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await _runner.RunCycleAsync(CancellationToken.None);

        _store.Codes = [];
        (await _reconciler.ReconcileAsync(_store, CancellationToken.None)).Should().Be(1);

        await _runner.RunCycleAsync(CancellationToken.None, includeLeaderOwned: false);

        _factory.Created.Should().ContainSingle("the feed lane left the request for the leader lane");
        Armed().Should().ContainSingle().Which.Grant.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.DevicesRead], "the arm still holds the grant it was built with");

        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().HaveCount(2, "the leader lane drains what the feed lane left");
    }

    private static PluginGrantState GrantState(PluginGrantState? previous, params string[] codes) =>
        PluginGrantState.Build([new PluginGrant(PluginGrant.BundledRepositoryId, TypeId, codes, [], [], Now)], previous);

    [Fact]
    public async Task An_arm_in_flight_while_its_types_grant_is_revoked_is_dropped_and_the_next_cycle_arms_it_on_the_new_grant()
    {
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];
        var first = GrantState(null, PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound);
        _generations.Publish(("plugin_grant", first));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.Hold = (reached, release.Task);
        var cycle = _runner.RunCycleAsync(CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        _store.Codes = [];
        _generations.Publish(("plugin_grant", GrantState(first)));
        release.SetResult();
        await cycle;

        Armed().Should().BeEmpty("the facade was wired with the revoked grant, so it is not recorded as armed");
        _factory.Created.Single().IsRunning.Should().BeFalse();
        _factory.Created.Single().IsDisposed.Should().BeTrue();

        _factory.Hold = null;
        await _runner.RunCycleAsync(CancellationToken.None);

        _factory.Created.Should().HaveCount(2);
        Armed().Should().ContainSingle().Which.Grant.Effective.Codes.Should().BeEmpty("the new arm is wired with what the row now grants");
    }

    [Fact]
    public async Task An_arm_in_flight_while_another_types_grant_changes_stays_armed()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        var first = GrantState(null, PluginPermissions.DevicesRead);
        _generations.Publish(("plugin_grant", first));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.Hold = (reached, release.Task);
        var cycle = _runner.RunCycleAsync(CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        _generations.Publish(("plugin_grant", PluginGrantState.Build(
            [new PluginGrant(PluginGrant.BundledRepositoryId, TypeId, [PluginPermissions.DevicesRead], [], [], Now),
             new PluginGrant(PluginGrant.BundledRepositoryId, OtherTypeId, [PluginPermissions.HttpOutbound], [], [], Now)], first)));
        release.SetResult();
        await cycle;

        _factory.Created.Should().ContainSingle().Which.IsRunning.Should().BeTrue();
        Armed().Should().ContainSingle();
    }

    private static PluginRuntimeRecords BootFinishedRecords()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(isActive: false, reason: null),
            identity, membership, Substitute.For<ISystemClock>(),
            Substitute.For<IHostApplicationLifetime>());
        records.MarkBootFinished();
        return records;
    }

    private sealed class NoRunningInstances : IRunningPluginGrants
    {
        public static readonly NoRunningInstances Instance = new();

        public IReadOnlyList<RunningPluginGrant> RunningGrants() => [];

        public bool TryRequestReloadForGrant(Guid instanceId, PluginEffectiveGrant current,
            out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(new CallResult.NotApplicable(),
                PluginInstanceManager.AnswerThrow.None, null));
            return false;
        }
    }

    private sealed class MutableGrantStore : IPluginGrantStore
    {
        public IReadOnlyCollection<string> Codes = Array.Empty<string>();
        public IReadOnlyCollection<string> Types = Array.Empty<string>();
        public IReadOnlyCollection<string> Hosts = Array.Empty<string>();

        public bool Throws { get; set; }

        public TaskCompletionSource? BlockNextLoad { get; set; }

        public TaskCompletionSource? LoadEntered { get; set; }

        public (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts) Row => (Codes, Types, Hosts);

        public async Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
        {
            if (Throws)
            {
                throw new InvalidOperationException("database unreachable");
            }

            if (BlockNextLoad is { } held)
            {
                BlockNextLoad = null;
                LoadEntered?.TrySetResult();
                LoadEntered = null;
                await held.Task;
            }

            return Row;
        }
    }

    private sealed class GrantScopedFactory(MutableGrantStore store, PluginManifestPermissions requested)
        : ITriggerPluginFactory
    {
        private readonly List<GrantScopedPlugin> _created = [];

        public bool ThrowOnStart { get; set; }

        public (TaskCompletionSource Reached, Task Release)? Hold { get; set; }

        public List<GrantScopedPlugin> Created
        {
            get { lock (_created) return [.. _created]; }
        }

        public string TriggerTypeId => TypeId;
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        {
            var plugin = new GrantScopedPlugin(store, requested) { ThrowOnStart = ThrowOnStart, Hold = Hold };
            lock (_created) _created.Add(plugin);
            return plugin;
        }
    }

    private sealed class GrantScopedPlugin(MutableGrantStore store, PluginManifestPermissions requested)
        : ITriggerPlugin, IGrantScopedPlugin
    {
        private PluginGrantSnapshot? _grant;

        public TriggerContext? Context { get; private set; }
        public bool IsRunning { get; private set; }
        public bool IsDisposed { get; private set; }
        public bool ThrowOnStart { get; init; }
        public (TaskCompletionSource Reached, Task Release)? Hold { get; init; }

        PluginGrantSnapshot? IGrantScopedPlugin.GrantSnapshot => _grant;

        void IGrantScopedPlugin.BuildOn(Reeve.Cluster.IGeneration? builtOn)
        {
        }

        public Task FireAsync() => Context!.FireAsync(null, null, CancellationToken.None);

        public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            Context = context;
            if (ThrowOnStart)
            {
                throw new InvalidOperationException("the module would not load");
            }

            var row = await store.LoadAsync(PluginGrant.BundledRepositoryId, TypeId, cancellationToken);
            if (Hold is { } hold)
            {
                hold.Reached.TrySetResult();
                await hold.Release.WaitAsync(cancellationToken);
            }

            _grant = new PluginGrantSnapshot(
                TypeId, PluginGrant.BundledRepositoryId, requested,
                PluginEffectiveGrant.Resolve(PluginGrant.BundledRepositoryId, requested, row));
            IsRunning = true;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _grant = null;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
