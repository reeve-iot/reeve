using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class SystemAlertBusSlotSwapTests
{
    private const string Owner = "com.example.alerts";
    private const string Bystander = "com.example.bystander";

    private readonly ConcurrentQueue<IPluginHostServices> _facades = new();
    private readonly IPluginHostServicesFactory _factory = Substitute.For<IPluginHostServicesFactory>();
    private readonly ConcurrentDictionary<IPluginHostServices, TaskCompletionSource> _grantedFacadeReleases = new();
    private Func<Exception?> _nextBuildFault = () => null;
    private bool _grantedFacades;

    public SystemAlertBusSlotSwapTests()
    {
        Recorder.Current = new Recorder();
        _factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (_nextBuildFault() is { } fault)
                    throw fault;
                var facade = _grantedFacades
                    ? GrantedFacade(call.Arg<PluginHostServicesContext>())
                    : Substitute.For<IPluginHostServices, IAsyncDisposable>();
                _facades.Enqueue(facade);
                return Task.FromResult(facade);
            });
    }

    [Fact]
    public async Task An_update_swaps_the_slot_in_place_and_the_next_alert_reaches_the_new_subscriber()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner), Entry<SecondSubscriber>(Bystander));
        await bus.PublishAsync(Alert("before"));

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<FirstSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before", "after"],
            "the first instance served the alert before the swap and the instance built from the new type serves the next");
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["before,after"], "another plugin's slot is left alone");
        await replacement.Retired;
        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task The_replaced_facade_stays_alive_until_the_delivery_in_progress_ends()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("warm-up"));
        var held = recorder.HoldNext();
        var inFlight = bus.PublishAsync(Alert("in-flight"));
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<FirstSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Retired.IsCompleted.Should().BeFalse();
        await FacadeOf(recorder, 0).DidNotReceive().DisposeAsync();
        held.Release.SetResult();
        await inFlight;
        await replacement.Retired.WaitAsync(TimeSpan.FromSeconds(5));
        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["warm-up,in-flight", "after"]);
    }

    [Fact]
    public async Task A_type_the_new_version_adds_gets_a_slot_and_a_dropped_type_is_withdrawn()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("before"));

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<SecondSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before"]);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["after"]);
        await replacement.Retired;
        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_first_install_adds_slots_for_its_types()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<SecondSubscriber>(Bystander));
        bus.HoldsSlotsOf(Owner).Should().BeFalse();

        await bus.ReplaceOwnedAsync(Owner, [Entry<FirstSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("first"));

        bus.HoldsSlotsOf(Owner).Should().BeTrue();
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["first"]);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["first"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_subscriber_that_cannot_be_built_or_activated_leaves_the_old_one_and_names_the_reason(bool activationThrows)
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("before"));
        if (activationThrows)
            recorder.ThrowOnNextConstruction = true;
        else
            _nextBuildFault = () => new InvalidOperationException("grant store unreachable");

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<FirstSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        _nextBuildFault = () => null;
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Failed);
        replacement.Reason.Should().Contain(nameof(FirstSubscriber));
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before,after"]);
        await FacadeOf(recorder, 0).DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task A_superseded_commit_swaps_nothing_and_disposes_what_it_built()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("before"));

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<SecondSubscriber>(Owner)], _ => false, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Superseded);
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before,after"]);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal([""], "the instance built for the superseded swap receives nothing");
        await ((IAsyncDisposable)_facades.Last()).Received(1).DisposeAsync();
        await FacadeOf(recorder, 0).DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task A_grant_that_moves_while_the_new_subscriber_is_built_builds_it_again()
    {
        var recorder = Recorder.Current;
        var guard = new RefusingArmGuard();
        var bus = Bus(guard, Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("before"));
        guard.Refusals = 1;

        var replacement = await bus.ReplaceOwnedAsync(Owner, [Entry<FirstSubscriber>(Owner)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before", "", "after"]);
        await FacadeOf(recorder, 1).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task An_uninstall_withdraws_the_slots_and_disposes_their_facades_after_the_delivery_in_progress_ends()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner), Entry<SecondSubscriber>(Bystander));
        await bus.PublishAsync(Alert("warm-up"));
        var held = recorder.HoldNext();
        var inFlight = bus.PublishAsync(Alert("in-flight"));
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var withdrawal = await bus.WithdrawOwnedAsync(Owner);

        withdrawal.Withdrawn.Should().Be(1);
        bus.HoldsSlotsOf(Owner).Should().BeFalse();
        withdrawal.Retired.IsCompleted.Should().BeFalse();
        await FacadeOf(recorder, 0).DidNotReceive().DisposeAsync();
        held.Release.SetResult();
        await inFlight;
        await withdrawal.Retired.WaitAsync(TimeSpan.FromSeconds(5));
        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
        await bus.PublishAsync(Alert("after"));
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["warm-up,in-flight"]);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["warm-up,in-flight,after"]);
    }

    [Fact]
    public async Task A_delivery_that_never_ends_holds_the_withdrawn_facade_only_for_the_drain_bound()
    {
        var recorder = Recorder.Current;
        var time = new FakeTimeProvider();
        var bus = Bus(null, time, Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("warm-up"));
        var held = recorder.HoldNext();
        _ = bus.PublishAsync(Alert("hung"));
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var withdrawal = await bus.WithdrawOwnedAsync(Owner);
        time.Advance(SystemAlertBus.DeliveryDrainBound - TimeSpan.FromSeconds(1));
        withdrawal.Retired.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        await withdrawal.Retired.WaitAsync(TimeSpan.FromSeconds(5));
        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
        held.Release.SetResult();
    }

    [Fact]
    public async Task An_uninstall_before_the_first_alert_builds_no_slot_for_the_type()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner), Entry<SecondSubscriber>(Bystander));

        var withdrawal = await bus.WithdrawOwnedAsync(Owner);
        await bus.PublishAsync(Alert("first"));

        withdrawal.Withdrawn.Should().Be(0);
        recorder.AlertsOf<FirstSubscriber>().Should().BeEmpty();
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["first"]);
    }

    [Fact]
    public async Task A_permission_rebuild_still_applies_after_a_slot_before_it_is_withdrawn()
    {
        _grantedFacades = true;
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner), Entry<SecondSubscriber>(Bystander));
        await bus.PublishAsync(Alert("before"));
        var seen = bus.SubscriberGrants().Single(grant => grant.Grant.PluginTypeId == Bystander);

        await bus.WithdrawOwnedAsync(Owner);
        var rebuild = await bus.RebuildForGrantAsync(seen, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        rebuild.Should().Be(AlertSubscriberRebuild.Rebuilt);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["before", "after"],
            "the pass rebuilds the slot whose grant it read, wherever that slot now stands");
        bus.SubscriberGrants().Should().ContainSingle().Which.Grant.Should().NotBeSameAs(seen.Grant);
    }

    [Fact]
    public async Task A_permission_rebuild_for_an_owner_withdrawn_before_it_finds_no_slot_and_builds_nothing()
    {
        _grantedFacades = true;
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner), Entry<SecondSubscriber>(Bystander));
        await bus.PublishAsync(Alert("before"));
        var seen = bus.SubscriberGrants().Single(grant => grant.Grant.PluginTypeId == Owner);
        var builtBefore = _facades.Count;

        await bus.WithdrawOwnedAsync(Owner);
        var rebuild = await bus.RebuildForGrantAsync(seen, CancellationToken.None);
        await bus.PublishAsync(Alert("after"));

        rebuild.Should().Be(AlertSubscriberRebuild.AlreadyMoved);
        _facades.Count.Should().Be(builtBefore);
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["before"]);
        recorder.AlertsOf<SecondSubscriber>().Should().Equal(["before,after"]);
    }

    [Fact]
    public async Task A_permission_rebuild_returns_at_once_and_disposes_the_replaced_facade_after_the_drain_bound()
    {
        _grantedFacades = true;
        var recorder = Recorder.Current;
        var time = new FakeTimeProvider();
        var bus = Bus(null, time, Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("warm-up"));
        var seen = bus.SubscriberGrants().Single();
        var held = recorder.HoldNext();
        _ = bus.PublishAsync(Alert("hung"));
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var rebuild = await bus.RebuildForGrantAsync(seen, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await bus.PublishAsync(Alert("after"));
        var released = ReleaseOf(recorder, 0);
        time.Advance(SystemAlertBus.DeliveryDrainBound - TimeSpan.FromSeconds(1));
        released.IsCompleted.Should().BeFalse("the delivery in progress still holds the replaced facade");
        time.Advance(TimeSpan.FromSeconds(1));

        rebuild.Should().Be(AlertSubscriberRebuild.Rebuilt);
        await released.WaitAsync(TimeSpan.FromSeconds(5));
        recorder.AlertsOf<FirstSubscriber>().Should().Equal(["warm-up,hung", "after"]);
        held.Release.SetResult();
    }

    [Fact]
    public async Task A_container_that_owns_the_bus_releases_the_armed_facades_when_disposed_synchronously()
    {
        var recorder = Recorder.Current;
        var bus = Bus(Entry<FirstSubscriber>(Owner));
        await bus.PublishAsync(Alert("armed"));
        var services = new ServiceCollection();
        services.AddSingleton(_ => bus);
        var container = services.BuildServiceProvider();
        container.GetRequiredService<SystemAlertBus>();

        container.Dispose();

        await FacadeOf(recorder, 0).Received(1).DisposeAsync();
    }

    private static IAsyncDisposable FacadeOf(Recorder recorder, int instance) => (IAsyncDisposable)recorder.Instances[instance].Host;

    private Task ReleaseOf(Recorder recorder, int instance) => _grantedFacadeReleases[recorder.Instances[instance].Host].Task;

    private IPluginHostServices GrantedFacade(PluginHostServicesContext context)
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resource = Substitute.For<IAsyncDisposable>();
        resource.DisposeAsync().Returns(_ =>
        {
            released.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var facade = new PluginHostServices(
            Substitute.For<IPluginAuditSink>(), Substitute.For<IDeviceEventSink>(), new MemoryCache(new MemoryCacheOptions()),
            NullLogger.Instance, Substitute.For<IPluginIssueRegistry>(), Substitute.For<IPluginDataProtector>(), "replica-a",
            context.Requested.Codes, PluginDeviceTypeScope.AllTypes, new Dictionary<Type, object>(), [resource])
        {
            GrantSnapshot = new PluginGrantSnapshot(
                context.PluginTypeId, context.RepositoryId, context.Requested, PluginEffectiveGrant.AtRequested(context.Requested)),
        };
        _grantedFacadeReleases[facade] = released;
        return facade;
    }

    private static PluginAlertSubscriberType Entry<T>(string owner) where T : ISystemAlertSubscriber =>
        new(typeof(T), owner, PluginManifestPermissions.Empty);

    private SystemAlertBus Bus(params PluginAlertSubscriberType[] entries) =>
        Bus(null, TimeProvider.System, entries);

    private SystemAlertBus Bus(IPluginGenerationGuard? guard, params PluginAlertSubscriberType[] entries) =>
        Bus(guard, TimeProvider.System, entries);

    private SystemAlertBus Bus(
        IPluginGenerationGuard? guard, TimeProvider time, params PluginAlertSubscriberType[] entries)
    {
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton(_factory);
        services.AddSingleton(systemUsers);
        if (guard is not null)
            services.AddSingleton(guard);
        var loadResult = new PluginLoadResult(
            PluginBootFactories.None, new DiscoveryMatcherIndex([]), [], entries, [], new HashSet<string>());
        return new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, loadResult, services.BuildServiceProvider(), time);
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

    internal sealed class Hold
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Recorder
    {
        private Hold? _next;

        public static Recorder Current { get; set; } = new();

        public List<RecordingSubscriber> Instances { get; } = [];

        public bool ThrowOnNextConstruction { get; set; }

        public Hold HoldNext() => _next = new Hold();

        public Hold? TakeHold() => Interlocked.Exchange(ref _next, null);

        public IReadOnlyList<string> AlertsOf<T>() =>
            Instances.Where(instance => instance is T).Select(instance => string.Join(",", instance.Alerts)).ToList();
    }

    internal abstract class RecordingSubscriber : ISystemAlertSubscriber
    {
        private readonly Recorder _recorder;

        protected RecordingSubscriber(IPluginHostServices host)
        {
            var recorder = Recorder.Current;
            if (recorder.ThrowOnNextConstruction)
            {
                recorder.ThrowOnNextConstruction = false;
                throw new InvalidOperationException("the subscriber refused to start");
            }

            Host = host;
            _recorder = recorder;
            lock (recorder.Instances)
                recorder.Instances.Add(this);
        }

        public IPluginHostServices Host { get; }

        public ConcurrentQueue<string> Alerts { get; } = new();

        public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            Alerts.Enqueue(alert.Code);
            if (_recorder.TakeHold() is { } hold)
            {
                hold.Entered.SetResult();
                await hold.Release.Task;
            }
        }
    }

    internal sealed class FirstSubscriber(IPluginHostServices host) : RecordingSubscriber(host);

    internal sealed class SecondSubscriber(IPluginHostServices host) : RecordingSubscriber(host);

    private sealed class RefusingArmGuard : IPluginGenerationGuard
    {
        public int Refusals { get; set; }

        public Reeve.Cluster.IGeneration? BeginBuild() => null;

        public bool TryArm(string pluginTypeId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) =>
            Refusals-- > 0 ? false : publish();

        public bool TryRegister(Guid instanceId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

        public IPluginDispatchView OpenDispatch() => throw new NotSupportedException();
    }
}
