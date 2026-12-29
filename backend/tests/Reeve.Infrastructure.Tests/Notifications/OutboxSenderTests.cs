using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Notifications;

public sealed class OutboxSenderTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider time = new(Now);
    private readonly QueueOutbox outbox = new();
    private readonly OutboxKick kick = new();
    private readonly Dictionary<Guid, INotificationSink> running = [];
    private IConfigView<DeliveryState> deliveries = new SettableConfigView<DeliveryState>();

    private OutboxSender Sender()
    {
        var recheck = Substitute.For<IAlertDeliveryRecheck>();
        recheck.RowsToSkipAsync(default!, default, default).ReturnsForAnyArgs(new HashSet<long>());
        var resolver = Substitute.For<IAlertNotificationSinkResolver>();
        resolver.Resolve(Arg.Any<Guid>()).Returns(call => running.GetValueOrDefault(call.Arg<Guid>()));
        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetOutputPlugins().Returns([]);
        var scopes = new ServiceCollection()
            .AddSingleton<IAlertDeliveryOutbox>(outbox)
            .AddScoped(_ => new AlertDeliveryDispatcher(outbox, recheck, resolver, HomeConfigs.Default, time, NullLogger<AlertDeliveryDispatcher>.Instance))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new OutboxSender(
            scopes, new NotificationSinkCatalog(scopes, plugins), kick, deliveries, time, NullLogger<OutboxSender>.Instance);
    }

    private Guid Sink(Func<Task> send)
    {
        var id = Guid.NewGuid();
        var sink = Substitute.For<INotificationSink>();
        sink.SendNotificationAsync(default!, default!, default, default, default).ReturnsForAnyArgs(_ => send());
        running[id] = sink;
        return id;
    }

    [Fact]
    public async Task A_sink_that_does_not_answer_delays_no_other_sink_and_gets_no_second_batch()
    {
        var answer = new TaskCompletionSource();
        var slow = Sink(() => answer.Task);
        var quick = Sink(() => Task.CompletedTask);
        var sender = Sender();
        var stuck = outbox.Add(slow);
        var first = outbox.Add(quick);

        await sender.RunOnceAsync(CancellationToken.None);
        await outbox.SentAsync(first).WaitAsync(Patience);
        var waiting = outbox.Add(slow);
        var second = outbox.Add(quick);
        await sender.RunOnceAsync(CancellationToken.None);
        await outbox.SentAsync(second).WaitAsync(Patience);

        outbox.SentAsync(stuck).IsCompleted.Should().BeFalse();
        outbox.Pending.Should().Equal(waiting);

        answer.SetResult();
        await sender.Sending.WaitAsync(Patience);
        await sender.RunOnceAsync(CancellationToken.None);
        await outbox.SentAsync(waiting).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_kick_sends_a_new_row_before_the_next_poll()
    {
        var sink = Sink(() => Task.CompletedTask);
        var sender = Sender();
        await sender.StartAsync(CancellationToken.None);
        await outbox.FirstPassAsync().WaitAsync(Patience);

        var row = outbox.Add(sink);
        kick.Kick();

        await outbox.SentAsync(row).WaitAsync(Patience);
        await sender.StopAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_new_row_is_found_by_the_poll_even_after_a_pass_that_failed()
    {
        var sink = Sink(() => Task.CompletedTask);
        var sender = Sender();
        outbox.FailNextClaim = true;
        await sender.StartAsync(CancellationToken.None);
        await outbox.FirstPassAsync().WaitAsync(Patience);

        var row = outbox.Add(sink);
        time.Advance(TimeSpan.FromSeconds(5));

        await outbox.SentAsync(row).WaitAsync(Patience);
        await sender.StopAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_tick_claims_only_while_a_row_is_pending_and_a_kick_claims_always()
    {
        deliveries = new SettableConfigView<DeliveryState>(new DeliveryState(false));
        var sink = Sink(() => Task.CompletedTask);
        var sender = Sender();

        await sender.RunOnceAsync(CancellationToken.None);
        outbox.Claims.Should().Be(0);
        outbox.Purges.Should().Be(1);
        var row = outbox.Add(sink);
        await sender.RunOnceAsync(CancellationToken.None, kicked: true);

        await outbox.SentAsync(row).WaitAsync(Patience);
        outbox.Claims.Should().Be(1);
    }

    [Fact]
    public async Task A_kick_reaches_the_running_sender_although_no_row_is_known_to_be_pending()
    {
        deliveries = new SettableConfigView<DeliveryState>(new DeliveryState(false));
        var sink = Sink(() => Task.CompletedTask);
        var sender = Sender();
        await sender.StartAsync(CancellationToken.None);

        var row = outbox.Add(sink);
        kick.Kick();

        await outbox.SentAsync(row).WaitAsync(Patience);
        await sender.StopAsync(CancellationToken.None).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_wait_tells_a_kick_from_a_tick_also_when_the_kick_finds_a_tick_waiting()
    {
        kick.Tick();
        (await kick.WaitAsync(CancellationToken.None).WaitAsync(Patience)).Should().BeFalse();

        kick.Kick();
        (await kick.WaitAsync(CancellationToken.None).WaitAsync(Patience)).Should().BeTrue();

        kick.Tick();
        kick.Kick();
        (await kick.WaitAsync(CancellationToken.None).WaitAsync(Patience)).Should().BeTrue();
    }

    [Fact]
    public async Task A_rescheduled_row_is_delivered_by_a_later_tick()
    {
        deliveries = new ComputedConfigView<DeliveryState>(() => new DeliveryState(outbox.Pending.Count > 0));
        var attempts = 0;
        var sink = Sink(() => ++attempts == 1 ? Task.FromException(new IOException("no answer")) : Task.CompletedTask);
        var sender = Sender();
        var row = outbox.Add(sink);
        await sender.RunOnceAsync(CancellationToken.None);
        await sender.Sending.WaitAsync(Patience);
        outbox.Pending.Should().Equal(row);

        await sender.RunOnceAsync(CancellationToken.None);

        await outbox.SentAsync(row).WaitAsync(Patience);
    }

    [Fact]
    public async Task Old_rows_are_purged_once_an_hour()
    {
        var sender = Sender();

        await sender.RunOnceAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(59));
        await sender.RunOnceAsync(CancellationToken.None);
        outbox.Purges.Should().Be(1);

        time.Advance(TimeSpan.FromMinutes(1));
        await sender.RunOnceAsync(CancellationToken.None);
        outbox.Purges.Should().Be(2);
    }

    private sealed class QueueOutbox : IAlertDeliveryOutbox
    {
        private readonly Lock gate = new();
        private readonly List<AlertDeliveryOutboxRow> pending = [];
        private readonly Dictionary<long, TaskCompletionSource> sent = [];
        private readonly TaskCompletionSource firstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long lastId;

        public bool FailNextClaim { get; set; }
        public int Claims { get; private set; }
        private readonly Dictionary<long, AlertDeliveryOutboxRow> claimedRows = [];
        public int Purges { get; private set; }

        public IReadOnlyList<long> Pending
        {
            get { lock (gate) return [.. pending.Select(row => row.Id)]; }
        }

        public long Add(Guid sink)
        {
            lock (gate)
            {
                pending.Add(new AlertDeliveryOutboxRow
                {
                    Id = ++lastId, AlertId = Guid.NewGuid(), SinkInstanceId = sink, Title = "t", Message = "m", Level = "info",
                    State = "Pending", CreatedAtUtc = Now, ExpiresAtUtc = Now.AddHours(24),
                });
                sent[lastId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return lastId;
            }
        }

        public Task SentAsync(long id)
        {
            lock (gate) return sent[id].Task;
        }

        public Task FirstPassAsync() => firstPass.Task;

        public Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(IReadOnlyCollection<Guid> runningSinks, IReadOnlyCollection<Guid> busySinks,
            int maxPerSink = 20, CancellationToken cancellationToken = default)
        {
            firstPass.TrySetResult();
            Claims++;
            if (FailNextClaim)
            {
                FailNextClaim = false;
                throw new InvalidOperationException("database down");
            }

            lock (gate)
            {
                var claimed = pending.Where(row => !busySinks.Contains(row.SinkInstanceId)).ToList();
                foreach (var row in claimed)
                {
                    row.ClaimToken = Guid.NewGuid();
                    pending.Remove(row);
                    claimedRows[row.Id] = row;
                }

                return Task.FromResult<IReadOnlyList<AlertDeliveryOutboxRow>>(claimed);
            }
        }

        public Task<int?> BeginAttemptAsync(long id, Guid claimToken, CancellationToken cancellationToken = default) => Task.FromResult<int?>(1);

        public Task<bool> MarkSentAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
        {
            lock (gate) sent[id].TrySetResult();
            return Task.FromResult(true);
        }

        public Task<int> PurgeAsync(CancellationToken cancellationToken = default)
        {
            Purges++;
            return Task.FromResult(0);
        }

        public Task<bool> RescheduleAsync(long id, Guid claimToken, TimeSpan delay, Exception reason, CancellationToken cancellationToken = default)
        {
            lock (gate) pending.Add(claimedRows[id]);
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(long id, Guid claimToken, string error, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Guid> RecipientAsync(long userNotificationId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
