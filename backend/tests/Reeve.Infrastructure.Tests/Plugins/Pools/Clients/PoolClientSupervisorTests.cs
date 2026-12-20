using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientSupervisorTests : IAsyncLifetime
{
    private static readonly Dictionary<string, string> Hashes = new() { ["garage"] = "0123456789abcdef0123456789abcdef" };

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    private readonly FakePhase phase = new(ReplicaPhase.Loading);
    private readonly ISafeModeState safeMode = Substitute.For<ISafeModeState>();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly FakePoolClientFactory factory;
    private readonly PoolClients clients;
    private readonly PoolClientSupervisor supervisor;

    public PoolClientSupervisorTests()
    {
        factory = new FakePoolClientFactory(clock);
        clients = new PoolClients(factory, PoolClientSettings.Default, clock, NullLogger<PoolClients>.Instance);
        supervisor = new PoolClientSupervisor(clients, Stores(), phase, generations, safeMode, clock, NullLogger<PoolClientSupervisor>.Instance);
    }

    private static PoolClusterStores Stores() =>
        new(Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.OrleansStore.OrleansDatabaseOptions()), NullLoggerFactory.Instance);

    private void SetPools(IReadOnlyDictionary<string, string> hashes)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginPoolState>(PluginPoolState.AggregateType).Returns(
            PluginPoolState.Build([.. hashes.Select(pair => new PluginPool(pair.Key, pair.Key, pair.Value, clock.GetUtcNow()))], null));
        generations.Current.Returns(generation);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await supervisor.StopAsync(CancellationToken.None);
        supervisor.Dispose();
    }

    [Fact]
    public async Task A_replica_that_is_not_serving_creates_no_client_and_creates_it_once_it_serves()
    {
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;
        factory.Created.Should().BeEmpty();

        phase.Set(ReplicaPhase.Serving);
        await phase.Waiting;

        factory.Created.Should().ContainSingle();
        clients.For("garage").Should().BeOfType<PoolClientResult.NotConnected>();
    }

    [Fact]
    public async Task A_replica_host_whose_run_already_disposed_its_container_is_stopped_again_by_its_retirement_without_failing()
    {
        phase.Set(ReplicaPhase.Serving);
        SetPools(Hashes);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(_ => clients);
        builder.Services.AddSingleton(services => new PoolClientSupervisor(services.GetRequiredService<PoolClients>(), Stores(), phase, generations, safeMode, clock, NullLogger<PoolClientSupervisor>.Instance));
        builder.Services.AddHostedService(services => services.GetRequiredService<PoolClientSupervisor>());
        using var host = builder.Build();
        var running = host.RunAsync();
        await phase.Waiting;

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await running;
        var retiring = () => host.StopAsync(CancellationToken.None);

        await retiring.Should().NotThrowAsync();
        factory.Created.Should().ContainSingle().Which.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_fenced_replica_disposes_its_clients_and_a_replica_that_serves_again_builds_them_again()
    {
        phase.Set(ReplicaPhase.Serving);
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;

        phase.Set(ReplicaPhase.Fenced);
        await phase.Waiting;
        factory.Created.Single().Disposed.Should().BeTrue();
        clients.For("garage").Should().BeOfType<PoolClientResult.Unknown>();

        phase.Set(ReplicaPhase.Serving);
        await phase.Waiting;
        factory.Created.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_replica_in_safe_mode_creates_no_client_while_it_serves()
    {
        safeMode.IsActive.Returns(true);
        phase.Set(ReplicaPhase.Serving);
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;

        factory.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_state_of_the_pools_is_applied_without_a_change_of_phase()
    {
        phase.Set(ReplicaPhase.Serving);
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;

        var idle = phase.NextIdle();
        SetPools(new Dictionary<string, string> { ["garage"] = Hashes["garage"], ["edge"] = "fedcba9876543210fedcba9876543210" });
        supervisor.Offer();
        await idle;

        factory.Created.Select(client => client.PoolId).Should().BeEquivalentTo(["garage", "edge"]);
    }

    [Fact]
    public async Task A_late_wake_up_of_an_older_state_changes_nothing_because_the_supervisor_reads_the_current_state()
    {
        phase.Set(ReplicaPhase.Serving);
        SetPools(new Dictionary<string, string> { ["garage"] = Hashes["garage"], ["edge"] = "fedcba9876543210fedcba9876543210" });
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;

        var idle = phase.NextIdle();
        supervisor.Offer();
        await idle;

        factory.Created.Select(client => client.PoolId).Should().BeEquivalentTo(["garage", "edge"]);
        factory.Created.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_creation_that_failed_is_tried_again_after_the_recheck_interval()
    {
        var failing = true;
        factory.Refusal = _ => failing ? new InvalidOperationException("authority unavailable") : null;
        phase.Set(ReplicaPhase.Serving);
        SetPools(Hashes);
        await supervisor.StartAsync(CancellationToken.None);
        await phase.Waiting;
        clients.For("garage").Should().BeOfType<PoolClientResult.NotConnected>();
        factory.Created.Should().BeEmpty();

        failing = false;
        var idle = phase.NextIdle();
        clock.Advance(PoolClientSupervisor.Recheck);
        await idle;

        factory.Created.Should().ContainSingle();
    }

    private sealed class FakePhase(ReplicaPhase initial) : IReplicaPhase
    {
        private readonly Lock gate = new();
        private readonly List<(ReplicaPhase Seen, TaskCompletionSource<ReplicaPhase> Changed)> waits = [];
        private TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ReplicaPhase current = initial;

        public ReplicaPhase Current
        {
            get
            {
                lock (gate)
                {
                    return current;
                }
            }
        }

        public Task Waiting => waiting.Task;

        public Task NextIdle()
        {
            lock (gate)
            {
                waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return waiting.Task;
            }
        }

        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                if (current != seen)
                {
                    return Task.FromResult(current);
                }

                var changed = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => changed.TrySetCanceled(cancellationToken));
                waits.Add((seen, changed));
                waiting.TrySetResult();
                return changed.Task;
            }
        }

        public void Set(ReplicaPhase to)
        {
            List<TaskCompletionSource<ReplicaPhase>> released;
            lock (gate)
            {
                current = to;
                released = [.. waits.Where(wait => wait.Seen != to).Select(wait => wait.Changed)];
                waits.RemoveAll(wait => wait.Seen != to);
                waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            foreach (var wait in released)
            {
                wait.TrySetResult(to);
            }
        }
    }
}
