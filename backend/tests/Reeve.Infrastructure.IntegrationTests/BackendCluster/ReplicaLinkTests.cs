using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class ReplicaLinkTests : IAsyncLifetime
{
    private const string Channel = "link-test";

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(3, services =>
        {
            services.AddClusterBus();
            services.AddSingleton(provider => new Host(provider.GetRequiredService<BackendSiloName>().Format()));
            services.AddSingleton<Stuck>();
            services.AddReplicaRequestHandler<WhoAreYouHandler, WhoAreYou, string>();
            services.AddReplicaRequestHandler<FindHandler, Find, string?>();
            services.AddReplicaRequestHandler<BreakHandler, Break, string>();
            services.AddReplicaRequestHandler<NeverHandler, Never, string>();
        });

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_message_reaches_every_other_replica_and_not_the_sender()
    {
        var inboxes = cluster.Silos.Select(silo => new Inbox(Bus(silo))).ToList();

        await Bus(cluster.Silos[0]).PublishAsync(Channel, "from 0");
        await Bus(cluster.Silos[1]).PublishAsync(Channel, "from 1");
        await inboxes[2].HoldsAsync(2);
        await inboxes[1].HoldsAsync(1);
        await inboxes[0].HoldsAsync(1);

        inboxes[0].Received.Should().Equal("from 1");
        inboxes[1].Received.Should().Equal("from 0");
        inboxes[2].Received.Should().BeEquivalentTo("from 0", "from 1");
    }

    [Fact]
    public async Task The_messages_of_one_sender_are_handled_in_the_order_they_were_published()
    {
        var inboxes = cluster.Silos.Skip(1).Select(silo => new Inbox(Bus(silo))).ToList();
        var sent = Enumerable.Range(0, 500).Select(number => number.ToString()).ToList();

        foreach (var message in sent)
        {
            await Bus(cluster.Silos[0]).PublishAsync(Channel, message);
        }

        foreach (var inbox in inboxes)
        {
            await inbox.HoldsAsync(sent.Count);
            inbox.Received.Should().Equal(sent);
        }
    }

    [Fact]
    public async Task A_blocked_subscriber_does_not_hold_up_another_one_of_its_channel()
    {
        var bus = Bus(cluster.Silos[1]);
        var release = new TaskCompletionSource();
        var blocked = new Inbox(bus, _ => release.Task);
        var free = new Inbox(bus);

        await Bus(cluster.Silos[0]).PublishAsync(Channel, "first");
        await Bus(cluster.Silos[0]).PublishAsync(Channel, "second");
        await free.HoldsAsync(2);
        await blocked.HoldsAsync(1);
        blocked.Received.Should().Equal("first");

        release.SetResult();
        await blocked.HoldsAsync(2);
        blocked.Received.Should().Equal("first", "second");
    }

    [Fact]
    public async Task A_handler_that_throws_still_gets_the_next_message_and_an_ended_subscription_gets_none()
    {
        var bus = Bus(cluster.Silos[1]);
        var throwing = new Inbox(bus, message => message == "first" ? throw new InvalidOperationException("broken") : Task.CompletedTask);
        var ended = new Inbox(bus);
        ended.Subscription.Dispose();

        await Bus(cluster.Silos[0]).PublishAsync(Channel, "first");
        await Bus(cluster.Silos[0]).PublishAsync(Channel, "second");
        await throwing.HoldsAsync(2);

        throwing.Received.Should().Equal("first", "second");
        ended.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_of_a_megabyte_arrives_whole()
    {
        var inbox = new Inbox(Bus(cluster.Silos[1]));
        var large = string.Concat(Enumerable.Range(0, 1_000_000).Select(index => (char)('a' + index % 26)));

        await Bus(cluster.Silos[0]).PublishAsync(Channel, large);
        await inbox.HoldsAsync(1);

        inbox.Received.Should().Equal(large);
    }

    [Fact]
    public async Task A_subscriber_reconciles_when_it_subscribes_and_when_a_replica_leaves_or_appears()
    {
        var reconciled = 0;
        using var subscription = Bus(cluster.Silos[0]).Subscribe<string>(
            Channel,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref reconciled);
                return Task.CompletedTask;
            });
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) == 1, Generous, "the subscriber did not reconcile at first");

        await cluster.StopAsync(cluster.Silos[2]);
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) == 2, Generous, "the subscriber did not reconcile for the stopped replica");
        await cluster.AddSiloAsync();
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) >= 3, Generous, "the subscriber did not reconcile for the new replica");
    }

    [Fact]
    public async Task A_subscriber_learns_of_a_loss_when_a_replica_leaves_and_not_when_one_appears()
    {
        var reconciled = 0;
        var lost = 0;
        using var subscription = Bus(cluster.Silos[0]).Subscribe<string>(
            Channel,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref reconciled);
                return Task.CompletedTask;
            },
            _ =>
            {
                Interlocked.Increment(ref lost);
                return Task.CompletedTask;
            });
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) == 1, Generous, "the subscriber did not reconcile at first");

        await cluster.AddSiloAsync();
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) >= 2, Generous, "the subscriber did not reconcile for the new replica");
        Volatile.Read(ref lost).Should().Be(0);

        await cluster.StopAsync(cluster.Silos[2]);
        await Spin.UntilAsync(() => Volatile.Read(ref lost) >= 1, Generous, "the stopped replica did not count as a loss");
    }

    [Fact]
    public async Task A_replica_that_sees_a_new_one_makes_it_read_its_state()
    {
        Bus(cluster.Silos[0]);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await cluster.AddSiloAsync(new SiloSetup
        {
            Services = services =>
            {
                services.AddClusterBus();
                services.AddSingleton<IHostedService>(provider => new Listener(provider.GetRequiredService<ReplicaLink>(), told));
            },
        });

        await told.Task.WaitAsync(Generous);
    }

    [Fact]
    public async Task A_replica_that_missed_a_message_reconciles_once_it_can_be_reached()
    {
        var refused = 0;
        var away = false;
        cluster.Silos[1].Main.GetRequiredService<ReplicaLink>().Received += (_, _) =>
        {
            if (Volatile.Read(ref away))
            {
                Interlocked.Increment(ref refused);
                throw new InvalidOperationException("unreachable");
            }
        };
        var reconciled = 0;
        var inbox = new Inbox(Bus(cluster.Silos[1]), onReconcile: () => Interlocked.Increment(ref reconciled));
        await Bus(cluster.Silos[0]).PublishAsync(Channel, "ready");
        await inbox.HoldsAsync(1);
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) == 2, Generous, "the subscriber did not reconcile at first and when the sender met its replica");
        Volatile.Write(ref away, true);

        await Bus(cluster.Silos[0]).PublishAsync(Channel, "missed");
        await Bus(cluster.Silos[0]).PublishAsync(Channel, "after it");
        await Spin.UntilAsync(() => Volatile.Read(ref refused) >= 3, Generous, "the notice was not repeated");
        Volatile.Read(ref reconciled).Should().Be(2);
        Volatile.Write(ref away, false);

        await inbox.HoldsAsync(2);
        inbox.Received.Should().Equal("ready", "after it");
        await Spin.UntilAsync(() => Volatile.Read(ref reconciled) == 3, Generous, "the notice did not reconcile the subscriber");
    }

    [Fact]
    public async Task Messages_still_reach_the_replicas_that_live_when_another_one_was_killed()
    {
        var inbox = new Inbox(Bus(cluster.Silos[1]));
        await cluster.KillAsync(cluster.Silos[2]);

        await Bus(cluster.Silos[0]).PublishAsync(Channel, "after the crash");
        await inbox.HoldsAsync(1);

        inbox.Received.Should().Equal("after the crash");
    }

    [Fact]
    public async Task A_request_is_answered_by_the_replica_that_was_asked_also_by_the_own_one()
    {
        foreach (var asked in cluster.Silos)
        {
            (await AskAsync<WhoAreYou, string>(asked.Replicas.Self.ReplicaId, new WhoAreYou()))
                .Should().Be(new ReplicaAnswer<string>.Answered(asked.Name));
        }
    }

    [Fact]
    public async Task An_answer_that_is_null_is_an_answer()
    {
        (await AskAsync<Find, string?>(ReplicaId(1), new Find("nothing"))).Should().Be(new ReplicaAnswer<string?>.Answered(null));
        (await AskAsync<Find, string?>(ReplicaId(1), new Find("something"))).Should().Be(new ReplicaAnswer<string?>.Answered("something"));
    }

    [Fact]
    public async Task A_replica_that_stopped_and_one_that_never_was_are_gone()
    {
        var stopped = ReplicaId(2);
        await cluster.StopAsync(cluster.Silos[2]);
        await Spin.UntilAsync(() => cluster.Silos[0].Replicas.Active.Count == 2, Generous, "the stopped replica was still listed");

        (await AskAsync<WhoAreYou, string>(stopped, new WhoAreYou())).Should().Be(new ReplicaAnswer<string>.Gone());
        (await AskAsync<WhoAreYou, string>("never-was", new WhoAreYou())).Should().Be(new ReplicaAnswer<string>.Gone());
    }

    [Fact]
    public async Task A_replica_that_dies_while_it_works_on_a_request_is_gone()
    {
        var asked = cluster.Silos[2];
        var answer = AskAsync<Never, string>(asked.Replicas.Self.ReplicaId, new Never());
        await asked.Main.GetRequiredService<Stuck>().Entered.Task.WaitAsync(Generous);

        await cluster.KillAsync(asked);

        (await answer).Should().Be(new ReplicaAnswer<string>.Gone());
    }

    [Fact]
    public async Task A_handler_that_throws_one_that_is_missing_and_one_that_takes_too_long_give_no_answer()
    {
        foreach (var asked in new[] { ReplicaId(0), ReplicaId(1) })
        {
            (await AskAsync<Break, string>(asked, new Break())).Should().Be(new ReplicaAnswer<string>.NoAnswer());
            (await AskAsync<Unhandled, string>(asked, new Unhandled())).Should().Be(new ReplicaAnswer<string>.NoAnswer());
            (await AskAsync<Never, string>(asked, new Never(), TimeSpan.FromMilliseconds(50)))
                .Should().Be(new ReplicaAnswer<string>.NoAnswer());
        }
    }

    [Fact]
    public async Task The_cancellation_of_the_asker_ends_the_wait_with_an_exception()
    {
        using var cancelled = new CancellationTokenSource();
        var answer = Requests(cluster.Silos[0]).AskAsync<Never, string>(ReplicaId(1), new Never(), Generous, cancelled.Token);
        await cluster.Silos[1].Main.GetRequiredService<Stuck>().Entered.Task.WaitAsync(Generous);

        await cancelled.CancelAsync();

        var wait = async () => await answer;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    private static IClusterBus Bus(ClusterSilo silo) => silo.Main.GetRequiredService<IClusterBus>();

    private static IReplicaRequests Requests(ClusterSilo silo) => silo.Main.GetRequiredService<IReplicaRequests>();

    private string ReplicaId(int silo) => cluster.Silos[silo].Replicas.Self.ReplicaId;

    private Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(string replicaId, TRequest request, TimeSpan? timeout = null) =>
        Requests(cluster.Silos[0]).AskAsync<TRequest, TAnswer>(replicaId, request, timeout ?? Generous, CancellationToken.None);

    private sealed class Inbox
    {
        private readonly ConcurrentQueue<string> received = new();

        public Inbox(IClusterBus bus, Func<string, Task>? then = null, Action? onReconcile = null) =>
            Subscription = bus.Subscribe<string>(Channel, (message, _) =>
            {
                received.Enqueue(message);
                return then?.Invoke(message) ?? Task.CompletedTask;
            }, _ =>
            {
                onReconcile?.Invoke();
                return Task.CompletedTask;
            });

        public IDisposable Subscription { get; }

        public IReadOnlyList<string> Received => [.. received];

        public Task HoldsAsync(int count) =>
            Spin.UntilAsync(() => received.Count >= count, Generous, $"{count} messages did not arrive");
    }

    private sealed class Listener : BackgroundService
    {
        public Listener(ReplicaLink link, TaskCompletionSource told) =>
            link.Received += (channel, _) =>
            {
                if (channel == ClusterChannels.MessagesMissed) told.TrySetResult();
            };

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    private sealed record Host(string Name);

    private sealed class Stuck
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record WhoAreYou;

    private sealed record Find(string Key);

    private sealed record Break;

    private sealed record Never;

    private sealed record Unhandled;

    private sealed class WhoAreYouHandler(Host host) : IReplicaRequestHandler<WhoAreYou, string>
    {
        public Task<string> HandleAsync(WhoAreYou request, CancellationToken ct) => Task.FromResult(host.Name);
    }

    private sealed class FindHandler : IReplicaRequestHandler<Find, string?>
    {
        public Task<string?> HandleAsync(Find request, CancellationToken ct) =>
            Task.FromResult(request.Key == "nothing" ? null : request.Key);
    }

    private sealed class BreakHandler : IReplicaRequestHandler<Break, string>
    {
        public Task<string> HandleAsync(Break request, CancellationToken ct) => throw new InvalidOperationException("broken");
    }

    private sealed class NeverHandler(Stuck stuck) : IReplicaRequestHandler<Never, string>
    {
        public async Task<string> HandleAsync(Never request, CancellationToken ct)
        {
            stuck.Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return string.Empty;
        }
    }
}
