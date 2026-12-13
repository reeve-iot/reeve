using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class SystemAlertBusPooledSlotTests
{
    private static readonly TimeSpan Guard = PooledAlertRig.Guard;

    [Fact]
    public async Task A_pooled_entry_is_matched_by_its_class_name_across_a_replace()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);
        var updated = rig.Alerts.Owner with { Version = "2.0.0" };

        var replacement = await bus.ReplaceOwnedAsync(
            ScopeRig.TypeId, [rig.Alerts.Entry(owner: updated)], RegistryCommits.Immediate, CancellationToken.None);
        await replacement.Retired.WaitAsync(Guard);
        await bus.PublishAsync(PooledAlertRig.Alert("after"));
        await rig.Alerts.WaitForDeliveriesAsync(2);

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        rig.Alerts.Delivered.Select(entry => entry.Alert.Code).Should().Equal(["before", "after"], "one slot serves each alert once");
        rig.Alerts.Activated.Should().HaveCount(2);
        rig.Alerts.Scopes.Closed.Should().ContainSingle().Which.BindingId.Should().Be(rig.Alerts.Scopes.Opened.First().BindingId);

        var added = await bus.ReplaceOwnedAsync(
            ScopeRig.TypeId, [rig.Alerts.Entry(owner: updated), rig.Alerts.Entry("Fixture.Alerts.Another", updated)], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(PooledAlertRig.Alert("both"));
        await rig.Alerts.WaitForDeliveriesAsync(4);

        added.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        rig.Alerts.Delivered.Select(entry => entry.Alert.Code).Should().Equal("before", "after", "both", "both");
        rig.Alerts.Activated.Select(entry => entry.Request.SubscriberType).Should().Contain("Fixture.Alerts.Another");
    }

    [Fact]
    public async Task A_retired_pooled_subscriber_s_scope_is_closed_before_its_facade_is_disposed_and_the_bus_never_disposes_a_subscriber_that_is_not_a_pooled_one()
    {
        await using var rig = await BusRig.StartAsync();
        var inProcess = InProcessAlertSubscribers.Entry(typeof(DisposableSubscriber), "com.example.in-process");
        var bus = await rig.NewBusAsync(rig.Alerts.Entry(), inProcess);
        rig.Alerts.Scopes.OnClose = (_, _) =>
        {
            rig.Events.Enqueue("scope-closed");
            return Task.CompletedTask;
        };
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);

        var replacement = await bus.ReplaceOwnedAsync(ScopeRig.TypeId, [rig.Alerts.Entry()], RegistryCommits.Immediate, CancellationToken.None);
        await replacement.Retired.WaitAsync(Guard);

        rig.Events.Should().Equal("scope-closed", "facade-disposed");
        var withdrawal = await bus.WithdrawOwnedAsync("com.example.in-process");
        await withdrawal.Retired.WaitAsync(Guard);
        rig.Events.Should().HaveCount(3, "the withdrawn in-process slot disposed its facade only");
        DisposableSubscriber.Disposed.Should().BeFalse("the bus never disposed a subscriber of an in-process entry");
    }

    [Fact]
    public async Task An_entry_that_is_not_pooled_is_refused()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync();
        var inProcess = new PluginAlertSubscriberType(typeof(UnpooledSubscriber), ScopeRig.TypeId, PluginManifestPermissions.Empty);

        var replacement = await bus.ReplaceOwnedAsync(ScopeRig.TypeId, [inProcess], RegistryCommits.Immediate, CancellationToken.None);
        await bus.PublishAsync(PooledAlertRig.Alert("after"));

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Failed);
        replacement.Reason.Should().Contain("runs in a pool");
        bus.HoldsSlotsOf(ScopeRig.TypeId).Should().BeFalse();
        UnpooledSubscriber.Constructed.Should().BeFalse("the bus never builds a subscriber type in the backend process");
    }

    [Fact]
    public async Task An_uninstall_withdraws_pooled_slots_and_closes_their_scopes()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        rig.Alerts.Scopes.OnClose = (_, _) =>
        {
            rig.Events.Enqueue("scope-closed");
            return Task.CompletedTask;
        };
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);

        var withdrawal = await bus.WithdrawOwnedAsync(ScopeRig.TypeId);
        await withdrawal.Retired.WaitAsync(Guard);
        await bus.PublishAsync(PooledAlertRig.Alert("after"));

        withdrawal.Withdrawn.Should().Be(1);
        bus.HoldsSlotsOf(ScopeRig.TypeId).Should().BeFalse();
        rig.Events.Should().Equal("scope-closed", "facade-disposed");
        rig.Alerts.Delivered.Select(entry => entry.Alert.Code).Should().Equal("before");
    }

    [Fact]
    public async Task A_pooled_close_that_outlasts_the_drain_bound_does_not_hold_the_retire()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Alerts.Scopes.OnClose = async (_, token) =>
        {
            closing.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);

        var withdrawal = await bus.WithdrawOwnedAsync(ScopeRig.TypeId);
        await closing.Task.WaitAsync(Guard);
        await rig.BusTime.WaitForTimerAsync();
        withdrawal.Retired.IsCompleted.Should().BeFalse("the close is still running");
        rig.BusTime.Advance(SystemAlertBus.DeliveryDrainBound);

        await withdrawal.Retired.WaitAsync(Guard);
        rig.Events.Should().Equal("facade-disposed");
    }

    [Fact]
    public async Task Disposing_the_bus_closes_its_pooled_subscribers()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        rig.Alerts.Scopes.OnClose = (_, _) =>
        {
            rig.Events.Enqueue("scope-closed");
            return Task.CompletedTask;
        };
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);

        await bus.DisposeAsync().AsTask().WaitAsync(Guard);

        rig.Events.Should().Equal("scope-closed", "facade-disposed");
        rig.Alerts.Scopes.Closed.Should().ContainSingle();
    }

    [Fact]
    public async Task The_grant_of_a_pooled_slot_names_the_described_class()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());

        await bus.PublishAsync(PooledAlertRig.Alert("build"));

        var grant = bus.SubscriberGrants().Should().ContainSingle().Subject;
        grant.SubscriberType.Should().Be("FixtureSubscriber");
        grant.Grant.PluginTypeId.Should().Be(ScopeRig.TypeId);
    }

    [Fact]
    public async Task A_grant_rebuild_gives_the_slot_a_new_pooled_subscriber_with_the_new_facade()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        await bus.PublishAsync(PooledAlertRig.Alert("before"));
        await rig.Alerts.WaitForDeliveriesAsync(1);
        var seen = bus.SubscriberGrants().Single();

        var rebuild = await bus.RebuildForGrantAsync(seen, CancellationToken.None);
        await bus.PublishAsync(PooledAlertRig.Alert("after"));
        await rig.Alerts.WaitForDeliveriesAsync(2);

        rebuild.Should().Be(AlertSubscriberRebuild.Rebuilt);
        rig.Facades.Should().HaveCount(2);
        var scopes = rig.Alerts.Scopes;
        scopes.Opened.Should().HaveCount(2);
        var replica = scopes.Replica.ReplicaId;
        scopes.Bindings.Find(scopes.Opened.First().BindingId, replica)?.HostServices.Should().BeSameAs(rig.Facades[0]);
        scopes.Bindings.Find(scopes.Opened.Last().BindingId, replica)!.HostServices.Should().BeSameAs(rig.Facades[1]);
        bus.SubscriberGrants().Single().Grant.Should().NotBeSameAs(seen.Grant);
    }

    [Fact]
    public async Task Building_a_pooled_slot_makes_no_pool_call()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync();
        var callsBefore = rig.Alerts.Scopes.Calls.Targets.Count;

        var replacement = await bus.ReplaceOwnedAsync(
            ScopeRig.TypeId, [rig.Alerts.Entry(), rig.Alerts.Entry("Fixture.Alerts.Another")], RegistryCommits.Immediate, CancellationToken.None);

        replacement.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        bus.HoldsSlotsOf(ScopeRig.TypeId).Should().BeTrue();
        rig.Alerts.Scopes.Calls.Targets.Count.Should().Be(callsBefore);
        rig.Alerts.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_under_a_parked_pooled_delivery_reaches_the_other_slots_at_once()
    {
        await using var rig = await BusRig.StartAsync();
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Alerts.OnDeliver = async (_, _, token) => await parked.Task.WaitAsync(token);
        var other = InProcessAlertSubscribers.Entry(typeof(RecordingSubscriber), "com.example.other");
        var bus = await rig.NewBusAsync(rig.Alerts.Entry(), other);
        RecordingSubscriber.Seen.Clear();

        await bus.PublishAsync(PooledAlertRig.Alert("first")).WaitAsync(Guard);
        await rig.Alerts.WaitForDeliveriesAsync(1);
        await bus.PublishAsync(PooledAlertRig.Alert("second")).WaitAsync(Guard);

        RecordingSubscriber.Seen.Should().Equal("first", "second");
        rig.Alerts.Delivered.Should().ContainSingle("the parked delivery holds the pooled slot's queue, not the bus");
        parked.SetResult();
        await rig.Alerts.WaitForDeliveriesAsync(2);
    }

    private sealed class MixedSubscribers(IPooledAlertSubscribers pooled, IPooledAlertSubscribers inProcess) : IPooledAlertSubscribers
    {
        public ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) =>
            entry.Type == typeof(PooledAlertSubscriber) ? pooled.Create(entry, hostServices) : inProcess.Create(entry, hostServices);
    }

    internal sealed class UnpooledSubscriber : ISystemAlertSubscriber
    {
        public static bool Constructed { get; private set; }

        public UnpooledSubscriber() => Constructed = true;

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class DisposableSubscriber : ISystemAlertSubscriber, IDisposable
    {
        public static bool Disposed { get; private set; }

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;

        public void Dispose() => Disposed = true;
    }

    internal sealed class RecordingSubscriber : ISystemAlertSubscriber
    {
        public static ConcurrentQueue<string> Seen { get; } = new();

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            Seen.Enqueue(alert.Code);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task An_alert_enqueued_by_the_name_of_a_pooled_slot_is_queued_to_that_slot_s_subscriber_and_delivered_once()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());

        var result = bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert("front-door"));
        await rig.Alerts.WaitForDeliveriesAsync(1);

        result.Should().Be(AlertEnqueueResult.Queued);
        rig.Alerts.Delivered.Select(entry => entry.Alert.Code).Should().Equal("front-door");
    }

    [Fact]
    public async Task An_alert_enqueued_by_a_name_no_slot_holds_finds_no_slot()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());

        bus.TryEnqueue(ScopeRig.TypeId, "Fixture.Alerts.Another", PooledAlertRig.Alert("front-door")).Should().Be(AlertEnqueueResult.NoSlot);
    }

    [Fact]
    public async Task An_alert_enqueued_for_a_type_finds_the_slot_of_that_type_when_two_types_hold_a_slot_by_one_name()
    {
        await using var rig = await BusRig.StartAsync();
        var other = new PluginAlertSubscriberType(typeof(PooledAlertSubscriber), "other.type", PluginManifestPermissions.Empty)
        {
            Name = PooledAlertRig.SubscriberName,
            Pooled = rig.Alerts.Owner,
        };
        var bus = await rig.NewBusAsync(other, rig.Alerts.Entry());
        var withdrawal = await bus.WithdrawOwnedAsync(ScopeRig.TypeId);
        await withdrawal.Retired.WaitAsync(Guard);

        var ofWithdrawnType = bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert("front-door"));
        var ofOtherType = bus.TryEnqueue("other.type", PooledAlertRig.SubscriberName, PooledAlertRig.Alert("front-door"));

        ofWithdrawnType.Should().Be(AlertEnqueueResult.NoSlot);
        ofOtherType.Should().Be(AlertEnqueueResult.Queued);
    }

    [Fact]
    public async Task An_alert_enqueued_for_a_slot_that_was_withdrawn_finds_no_slot()
    {
        await using var rig = await BusRig.StartAsync();
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        var withdrawal = await bus.WithdrawOwnedAsync(ScopeRig.TypeId);
        await withdrawal.Retired.WaitAsync(Guard);

        bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert("front-door")).Should().Be(AlertEnqueueResult.NoSlot);
    }

    [Fact]
    public async Task An_alert_enqueued_while_the_slot_s_queue_is_full_is_answered_full_and_is_not_delivered()
    {
        await using var rig = await BusRig.StartAsync();
        rig.Alerts.OnDeliver = (_, _, token) => Task.Delay(Timeout.Infinite, token);
        var bus = await rig.NewBusAsync(rig.Alerts.Entry());
        bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert("held")).Should().Be(AlertEnqueueResult.Queued);
        await rig.Alerts.WaitForDeliveriesAsync(1);
        for (var queued = 0; queued < PooledAlertSubscriber.MaxQueued; queued++)
        {
            bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert($"queued-{queued}")).Should().Be(AlertEnqueueResult.Queued);
        }

        var result = bus.TryEnqueue(ScopeRig.TypeId, PooledAlertRig.SubscriberName, PooledAlertRig.Alert("one-too-many"));

        result.Should().Be(AlertEnqueueResult.Full);
        rig.Alerts.Delivered.Select(entry => entry.Alert.Code).Should().Equal("held");
    }

    private sealed class BusRig : IAsyncDisposable
    {
        private readonly IPluginHostServicesFactory factory = Substitute.For<IPluginHostServicesFactory>();
        private readonly List<SystemAlertBus> buses = [];

        private BusRig()
        {
        }

        public PooledAlertRig Alerts { get; private set; } = null!;

        public ConcurrentQueue<string> Events { get; } = new();

        public List<IPluginHostServices> Facades { get; } = [];

        public BusTimers BusTime { get; } = new();

        public static async Task<BusRig> StartAsync()
        {
            var rig = new BusRig { Alerts = await PooledAlertRig.StartAsync() };
            rig.factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(rig.NewFacade(call.Arg<PluginHostServicesContext>())));
            return rig;
        }

        public async Task<SystemAlertBus> NewBusAsync(params PluginAlertSubscriberType[] entries)
        {
            var systemUsers = Substitute.For<IPluginSystemUserResolver>();
            systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ReeveDbContext>(options => options
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            services.AddSingleton(factory);
            services.AddSingleton(systemUsers);
            var provider = services.BuildServiceProvider();
            var bus = new SystemAlertBus(
                [], NullLogger<SystemAlertBus>.Instance, provider, BusTime, new MixedSubscribers(Alerts.Factory, new InProcessAlertSubscribers(provider)));
            lock (buses)
            {
                buses.Add(bus);
            }

            await InProcessAlertSubscribers.SeedAsync(bus, entries);
            return bus;
        }

        public async ValueTask DisposeAsync()
        {
            SystemAlertBus[] held;
            lock (buses)
            {
                held = [.. buses];
            }

            await Alerts.CancelHeldHandlersAsync();
            foreach (var bus in held)
            {
                await bus.DisposeAsync().AsTask().WaitAsync(Guard);
            }

            await Alerts.DisposeAsync();
        }

        private IPluginHostServices NewFacade(PluginHostServicesContext context)
        {
            var resource = Substitute.For<IAsyncDisposable>();
            resource.DisposeAsync().Returns(_ =>
            {
                Events.Enqueue("facade-disposed");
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
            lock (Facades)
            {
                Facades.Add(facade);
            }

            return facade;
        }
    }

    private sealed class BusTimers : FakeTimeProvider
    {
        private readonly object gate = new();
        private readonly List<TaskCompletionSource> waiting = [];
        private int created;

        public Task WaitForTimerAsync()
        {
            lock (gate)
            {
                if (created > 0)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add(signal);
                return signal.Task.WaitAsync(Guard);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            lock (gate)
            {
                created++;
                foreach (var signal in waiting)
                {
                    signal.TrySetResult();
                }

                waiting.Clear();
            }

            return timer;
        }
    }
}
