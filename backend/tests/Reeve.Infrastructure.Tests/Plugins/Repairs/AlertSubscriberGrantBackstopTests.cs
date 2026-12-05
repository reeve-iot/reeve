using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class AlertSubscriberGrantBackstopTests : IAsyncLifetime
{
    private const string TypeId = "GrantScoped";
    private const string OtherTypeId = "other.type";
    private const string FirstAlert = "first-alert";
    private const string SecondAlert = "second-alert";
    private const string ThirdAlert = "third-alert";

    private static readonly PluginManifestPermissions Requested = new(
        [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>());

    private readonly string _databaseName = $"alert-subscriber-grant-backstop-scope-{Guid.NewGuid():N}";
    private readonly MutableGrantStore _store = new();
    private readonly FakeGenerationStore _generations = new();
    private readonly RecordingLogger _logs = new();
    private ServiceProvider _provider = null!;
    private ReeveDbContext _db = null!;
    private HoldableHostFactory _factory = null!;
    private SystemAlertBus _alertBus = null!;
    private PluginGrantReconciler _reconciler = null!;

    public ValueTask InitializeAsync()
    {
        RecordingSubscriber.Reset();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(_databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton<IPluginHostServicesFactory>(_factory = new HoldableHostFactory(RealFactory()));
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        services.AddSingleton(systemUsers);
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns((IClusterScope?)null);
        services.AddSingleton<IPluginGenerationGuard>(new PluginGenerationGuard(_generations, scopes));
        _provider = services.BuildServiceProvider();

        _db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(_databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

        _alertBus = new SystemAlertBus([], _logs, _provider, null, new InProcessAlertSubscribers(_provider));

        _reconciler = new PluginGrantReconciler(
            NoRunningInstances.Instance, NoArmedTriggers.Instance, _alertBus, _logs);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private async Task<Guid> SeedReleaseAsync()
    {
        var repositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var manifestJson = JsonSerializer.Serialize(new
        {
            pluginTypeId = TypeId,
            loader = "native",
            dllAssetName = "GrantScoped.dll",
            version = "1.0.0",
            displayName = "Grant Scoped",
            sha256 = new string('0', 64),
            permissions = new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound },
            hosts = new[] { PluginHostScope.AnyHostToken },
        });

        _db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, "1.0.0", DateTimeOffset.UtcNow, manifestJson,
            assetDownloadUrl: "https://example.invalid/1.0.0.zip",
            sha256: new string('0', 64), isYanked: false, createdAtUtc: DateTimeOffset.UtcNow));
        await _db.SaveChangesAsync();
        return repositoryId;
    }

    private PluginHostServicesFactory RealFactory()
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
            grantStore: _store,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "replica-A", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }

    private readonly SemaphoreSlim _seeding = new(1, 1);
    private bool _seeded;

    private async Task PublishAsync(string code)
    {
        await _seeding.WaitAsync();
        try
        {
            if (!_seeded)
            {
                await _alertBus.ReplaceOwnedAsync(
                    TypeId, [InProcessAlertSubscribers.Entry(typeof(RecordingSubscriber), TypeId, Requested)], RegistryCommits.Immediate, CancellationToken.None);
                _seeded = true;
            }
        }
        finally
        {
            _seeding.Release();
        }

        await _alertBus.PublishAsync(new RepairsIssueRaisedEvent(
        IssueId: Guid.NewGuid(),
        PluginInstanceId: Guid.NewGuid(),
        Code: code,
        Severity: "Error",
        Message: "Something went wrong.",
        FixHint: null,
        RepairFlowId: null,
        RaisedAtUtc: DateTimeOffset.UtcNow));
    }

    private Task<int> PassAsync() => _reconciler.ReconcileAsync(_store, CancellationToken.None);

    private void FullRow() =>
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];

    private void PublishGrant(params string[] codes) =>
        _generations.Publish((PluginGrantConvergence.AggregateType, PluginGrantState.Build(
            [new PluginGrant(PluginGrant.BundledRepositoryId, TypeId, codes, [], [], DateTimeOffset.UtcNow)], null)));

    private static async Task WaitForAsync(Func<bool> condition)
    {
        await Spin.UntilAsync(condition);
    }

    private static IEnumerable<IReadOnlyCollection<string>> EveryDelivery() =>
        RecordingSubscriber.Instances.SelectMany(instance => instance.Alerts.Select(instance.CodesAt));

    [Fact]
    public async Task A_subscriber_is_built_from_the_generation_and_not_from_the_table()
    {
        FullRow();
        PublishGrant();

        await PublishAsync(FirstAlert);

        RecordingSubscriber.Instances.Should().ContainSingle().Which.CodesAt(FirstAlert).Should().BeEmpty(
            "the build began on a generation that grants nothing, whatever the table says");
    }

    [Fact]
    public async Task A_revocation_that_lands_while_the_first_subscriber_is_built_never_reaches_a_delivery_it_could_have_served()
    {
        PublishGrant(PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.HoldNextCreate(held);
        var first = Task.Run(() => PublishAsync(FirstAlert));
        await _factory.Held.WaitAsync(TimeSpan.FromSeconds(5));

        PublishGrant();
        held.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await PublishAsync(SecondAlert);
        await WaitForAsync(() => ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Count == 1);
        await PublishAsync(ThirdAlert);

        EveryDelivery().Should().NotBeEmpty("the retry on the generation that carries the revocation delivers");
        EveryDelivery().Should().NotBeEmpty().And.OnlyContain(codes => codes.Count == 0,
            "a facade built before the revocation is refused at install and never serves an alert");
        ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single().Grant.Effective.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_revocation_that_lands_while_a_replacement_is_built_leaves_the_replacement_unpublished()
    {
        PublishGrant(PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound);
        await PublishAsync(FirstAlert);
        PublishGrant(PluginPermissions.DevicesRead);
        var seen = ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.HoldNextCreate(held);
        var rebuild = Task.Run(() => ((IAlertSubscriberGrants)_alertBus).RebuildForGrantAsync(seen, CancellationToken.None));
        await _factory.Held.WaitAsync(TimeSpan.FromSeconds(5));

        PublishGrant();
        held.SetResult();

        (await rebuild).Should().Be(AlertSubscriberRebuild.AlreadyMoved, "the replacement was built from a state Current no longer holds");
        await PublishAsync(SecondAlert);
        RecordingSubscriber.Instances.Skip(1).SelectMany(instance => instance.Alerts).Should().BeEmpty(
            "no alert is delivered to the replacement that was refused; the next pass builds one on the revocation");
    }

    [Fact]
    public async Task An_unchanged_grant_keeps_the_subscriber()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        (await PassAsync()).Should().Be(0, "an unchanged row asks for nothing");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().ContainSingle("no rebuild means no second activation");
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert, SecondAlert]);
        RecordingSubscriber.Instances[0].CodesAt(SecondAlert).Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_revoked_grant_rebuilds_the_subscriber_on_the_next_pass_with_no_hint()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        _store.Codes = [];
        (await PassAsync()).Should().Be(1, "the subscriber no longer agrees with the row");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert],
            "the instance wired with the revoked grant got nothing after it was replaced");
        RecordingSubscriber.Instances[1].Alerts.Should().BeEquivalentTo([SecondAlert]);
        RecordingSubscriber.Instances[1].CodesAt(SecondAlert).Should().BeEmpty(
            "the replacement was activated against the row the pass read");
    }

    [Fact]
    public async Task A_widened_grant_rebuilds_too()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await PublishAsync(FirstAlert);

        FullRow();
        (await PassAsync()).Should().Be(1, "an addition moves the facade as much as a removal does");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[1].CodesAt(SecondAlert).Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task A_pass_whose_row_cannot_be_read_keeps_the_subscriber()
    {
        _store.Codes = [PluginPermissions.DevicesRead];
        await PublishAsync(FirstAlert);

        _store.Throws = true;
        var pass = async () => await PassAsync();

        await pass.Should().ThrowAsync<InvalidOperationException>();

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().ContainSingle("a row that could not be read is not a moved row");
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert, SecondAlert]);
        RecordingSubscriber.Instances[0].CodesAt(SecondAlert).Should()
            .BeEquivalentTo([PluginPermissions.DevicesRead]);
    }

    [Fact]
    public async Task A_rebuild_that_fails_withdraws_the_subscriber_and_a_later_pass_restores_it()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        _store.Codes = [];
        _factory.ThrowNextCreate();
        (await PassAsync()).Should().Be(0, "a withdrawal is not a rebuild");
        _logs.Records.Should().Contain(record => record.Level == LogLevel.Warning
            && record.Message.Contains("withdrawn"), "the operator has to know the subscriber stopped receiving alerts");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().ContainSingle("the withdrawn slot delivers to nothing");
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert]);

        (await PassAsync()).Should().Be(1, "every later pass retries a withdrawn slot");
        await PublishAsync(ThirdAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[1].Alerts.Should().BeEquivalentTo([ThirdAlert]);
        RecordingSubscriber.Instances[1].CodesAt(ThirdAlert).Should().BeEmpty();
    }

    [Fact]
    public async Task A_withdrawn_subscriber_is_rebuilt_even_when_the_row_went_back()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        _store.Codes = [];
        _factory.ThrowNextCreate();
        await PassAsync();
        _store.Codes = [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound];

        (await PassAsync()).Should().Be(1,
            "the withdrawn slot holds no live facade, so a row that agrees with its stale snapshot does not restore it");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[1].CodesAt(SecondAlert).Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound]);
    }

    [Fact]
    public async Task An_uninstalled_type_whose_releases_are_gone_is_rebuilt_onto_the_baseline_not_its_request()
    {
        var repositoryId = await SeedReleaseAsync();

        using (var probe = _provider.CreateScope())
        {
            (await probe.ServiceProvider.GetRequiredService<ReeveDbContext>()
                .PluginRepositoryReleases.CountAsync()).Should().Be(1,
                "the seeded release must be visible to the scopes the first build resolves its context from");
        }

        FullRow();
        await PublishAsync(FirstAlert);

        RecordingSubscriber.Instances[0].CodesAt(FirstAlert).Should().BeEquivalentTo(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
            "the seeded release is the identity the initial build resolved");
        ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single().Grant.RepositoryId.Should().Be(repositoryId,
            "the facade must be wired from the release's repository id, not the bundled sentinel");

        _db.PluginRepositoryReleases.RemoveRange(await _db.PluginRepositoryReleases.ToListAsync());
        await _db.SaveChangesAsync();
        _store.Missing = true;

        (await PassAsync()).Should().Be(1,
            "the row no longer answers for the identity the facade was wired from");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[1].CodesAt(SecondAlert).Should().BeEmpty(
            "the rebuild wires the identity the pass compared, so a release that is gone cannot widen it to its whole request");
    }

    [Fact]
    public async Task A_rebuild_for_a_snapshot_already_replaced_is_refused()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        var seen = ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single();

        (await ((IAlertSubscriberGrants)_alertBus).RebuildForGrantAsync(seen, CancellationToken.None))
            .Should().Be(AlertSubscriberRebuild.Rebuilt);
        (await ((IAlertSubscriberGrants)_alertBus).RebuildForGrantAsync(seen, CancellationToken.None))
            .Should().Be(AlertSubscriberRebuild.AlreadyMoved, "the slot no longer holds the snapshot compared");

        RecordingSubscriber.Instances.Should().HaveCount(2, "one real change is one rebuild, however many passes saw it");
    }

    [Fact]
    public async Task Two_passes_over_one_change_rebuild_it_once()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.HoldNextCreate(held);
        _store.Codes = [];
        var first = Task.Run(() => PassAsync());
        await _factory.Held.WaitAsync(TimeSpan.FromSeconds(5));

        var second = Task.Run(() => PassAsync());
        held.SetResult();

        (await first).Should().Be(1, "the first pass rebuilds the subscriber onto the row it read");
        (await second).Should().Be(0, "the pass after it reads the rebuilt snapshot, which already agrees with the row");

        RecordingSubscriber.Instances.Should().HaveCount(2, "one real change is one rebuild, however many passes saw it");

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances[1].Alerts.Should().BeEquivalentTo([SecondAlert]);
        RecordingSubscriber.Instances[1].CodesAt(SecondAlert).Should().BeEmpty();
    }

    [Fact]
    public async Task An_alert_raised_while_a_rebuild_is_held_reaches_the_old_subscriber_without_waiting()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.HoldNextCreate(held);
        _store.Codes = [];
        var pass = Task.Run(() => PassAsync());
        await _factory.Held.WaitAsync(TimeSpan.FromSeconds(5));

        await PublishAsync(SecondAlert).WaitAsync(TimeSpan.FromSeconds(5));

        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert, SecondAlert],
            "a publish never waits on a rebuild, so the alert reaches the subscriber still in place");

        held.SetResult();
        (await pass).Should().Be(1);

        await PublishAsync(ThirdAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert, SecondAlert]);
        RecordingSubscriber.Instances[1].Alerts.Should().BeEquivalentTo([ThirdAlert]);
    }

    [Fact]
    public async Task A_delivery_in_flight_when_the_rebuild_lands_finishes_on_a_live_subscriber()
    {
        FullRow();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingSubscriber.Gate = held;
        var delivery = Task.Run(() => PublishAsync(FirstAlert));
        var first = await RecordingSubscriber.FirstCreated.WaitAsync(TimeSpan.FromSeconds(5));
        await first.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        RecordingSubscriber.Gate = null;

        var replaced = ((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single().Grant;
        _store.Codes = [];
        var pass = Task.Run(PassAsync);
        await WaitForAsync(() => !ReferenceEquals(((IAlertSubscriberGrants)_alertBus).SubscriberGrants().Single().Grant, replaced));
        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().HaveCount(2);
        RecordingSubscriber.Instances[1].Alerts.Should().BeEquivalentTo([SecondAlert],
            "the swap never waited for the delivery, and the alert it held went to the subscriber it read");

        held.SetResult();
        await delivery.WaitAsync(TimeSpan.FromSeconds(5));
        (await pass.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);

        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert]);
        RecordingSubscriber.Instances[0].Disposed.Should().BeFalse(
            "the replaced subscriber is dropped, never disposed under a delivery that still holds it");
    }

    [Fact]
    public async Task A_rebuild_cancelled_by_shutdown_keeps_the_subscriber()
    {
        FullRow();
        await PublishAsync(FirstAlert);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.HoldNextCreate(held);
        _store.Codes = [];
        using var shutdown = new CancellationTokenSource();
        var pass = Task.Run(() => _reconciler.ReconcileAsync(_store, shutdown.Token));
        await _factory.Held.WaitAsync(TimeSpan.FromSeconds(5));

        await shutdown.CancelAsync();
        held.SetResult();

        var cancelled = async () => await pass;
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        await PublishAsync(SecondAlert);

        RecordingSubscriber.Instances.Should().ContainSingle("a shutdown leaves the slot exactly as it was");
        RecordingSubscriber.Instances[0].Alerts.Should().BeEquivalentTo([FirstAlert, SecondAlert]);
    }

    private static PluginRuntimeRecords BootFinishedRecords()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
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

    private sealed class NoArmedTriggers : IArmedTriggerGrants
    {
        public static readonly NoArmedTriggers Instance = new();

        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];

        public void RequestRearm(ArmedTriggerGrant seen)
        {
        }
    }

    private sealed class HoldableHostFactory(IPluginHostServicesFactory inner) : IPluginHostServicesFactory
    {
        private TaskCompletionSource? hold;
        private TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int throwNext;

        public Task Held => entered.Task;

        public void HoldNextCreate(TaskCompletionSource gate)
        {
            hold = gate;
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ThrowNextCreate() => Interlocked.Exchange(ref throwNext, 1);

        public async Task<IPluginHostServices> CreateAsync(PluginHostServicesContext context, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref hold, null) is { } gate)
            {
                var released = gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                entered.TrySetResult();
                await released.ConfigureAwait(false);
            }

            if (Interlocked.Exchange(ref throwNext, 0) == 1)
            {
                throw new InvalidOperationException("the facade would not build");
            }

            return await inner.CreateAsync(context, ct).ConfigureAwait(false);
        }
    }

    private sealed class MutableGrantStore : IPluginGrantStore
    {
        public IReadOnlyCollection<string> Codes = Array.Empty<string>();
        public IReadOnlyCollection<string> Types = Array.Empty<string>();
        public IReadOnlyCollection<string> Hosts = Array.Empty<string>();

        public bool Throws { get; set; }

        public bool Missing { get; set; }

        public TaskCompletionSource? BlockNextLoad { get; set; }

        public bool LoadsBlocked { get; private set; }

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

            if (Missing)
            {
                return null;
            }

            if (BlockNextLoad is { } held)
            {
                BlockNextLoad = null;
                LoadsBlocked = true;
                await held.Task;
            }

            return Row;
        }
    }

    private sealed class RecordingSubscriber : ISystemAlertSubscriber, IDisposable
    {
        private static readonly List<RecordingSubscriber> All = new();
        private static readonly object GateLock = new();
        private static TaskCompletionSource<RecordingSubscriber> firstCreated = NewFirstCreated();

        private readonly object state = new();
        private readonly List<string> alerts = new();
        private readonly List<IReadOnlyCollection<string>> codesAtDelivery = new();
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource? gate;

        public RecordingSubscriber(IPluginHostServices host)
        {
            Host = host;
            gate = Gate;
            lock (All) All.Add(this);
            firstCreated.TrySetResult(this);
        }

        private static TaskCompletionSource<RecordingSubscriber> NewFirstCreated() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TaskCompletionSource? gateValue;

        public static TaskCompletionSource? Gate
        {
            get { lock (GateLock) return gateValue; }
            set { lock (GateLock) gateValue = value; }
        }

        public static Task<RecordingSubscriber> FirstCreated => firstCreated.Task;

        public static RecordingSubscriber[] Instances
        {
            get { lock (All) return [.. All]; }
        }

        public static void Reset()
        {
            lock (All) All.Clear();
            firstCreated = NewFirstCreated();
            Gate = null;
        }

        public IPluginHostServices Host { get; }

        public bool Disposed { get; private set; }

        public Task Entered => entered.Task;

        public IReadOnlyList<string> Alerts
        {
            get { lock (state) return [.. alerts]; }
        }

        public IReadOnlyCollection<string> CodesAt(string code)
        {
            lock (state)
            {
                var index = alerts.IndexOf(code);
                return index < 0 ? [] : codesAtDelivery[index];
            }
        }

        public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            lock (state)
            {
                alerts.Add(alert.Code);
                codesAtDelivery.Add(Host.GrantedPermissions);
            }

            entered.TrySetResult();
            if (gate is { } held)
            {
                await held.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingLogger : ILogger<PluginGrantReconciler>, ILogger<SystemAlertBus>
    {
        public readonly List<(LogLevel Level, string Message)> Records = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Records.Add((logLevel, formatter(state, exception)));
    }
}
