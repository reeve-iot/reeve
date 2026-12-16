using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class PoolHostKeysTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider time = new();
    private readonly LocalPools pools = new();
    private readonly RecordingKeys keys = new();
    private readonly PoolHostUnit unit;
    private readonly PoolHostKeys hostKeys;

    public PoolHostKeysTests()
    {
        unit = new PoolHostUnit(pools, NullLogger<PoolHostUnit>.Instance);
        hostKeys = new PoolHostKeys(pools, unit, new Lazy<IKeyedResources>(keys), time, NullLogger<PoolHostKeys>.Instance);
    }

    [Fact]
    public async Task A_key_acquired_for_a_pool_this_replica_hosts_is_held_until_its_tenure_is_lost()
    {
        pools.Publish("garage");
        var tenure = new RecordingTenure("garage", 1);

        await unit.OnAcquiredAsync(tenure, CancellationToken.None);
        var heldWhileOwned = unit.Holds("garage");
        await unit.OnLostAsync(tenure);

        heldWhileOwned.Should().BeTrue();
        unit.Holds("garage").Should().BeFalse();
        tenure.Ended.Should().BeFalse();
    }

    [Fact]
    public async Task A_key_acquired_after_the_pool_s_session_ended_here_is_ended()
    {
        var tenure = new RecordingTenure("garage", 1);

        await unit.OnAcquiredAsync(tenure, CancellationToken.None);

        tenure.Ended.Should().BeTrue("a key no session stands behind would draw requests the pool cannot answer here");
        unit.Holds("garage").Should().BeFalse();
    }

    [Fact]
    public async Task The_loss_of_an_earlier_tenure_leaves_the_current_tenure_held()
    {
        pools.Publish("garage");
        var earlier = new RecordingTenure("garage", 1);
        var current = new RecordingTenure("garage", 2);
        await unit.OnAcquiredAsync(earlier, CancellationToken.None);
        await unit.OnAcquiredAsync(current, CancellationToken.None);

        await unit.OnLostAsync(earlier);

        unit.Holds("garage").Should().BeTrue();
        unit.Tenures.Should().ContainSingle().Which.Should().BeSameAs(current);
    }

    [Fact]
    public async Task A_tenure_whose_loss_came_before_its_start_is_not_held_and_the_pool_s_key_is_created_again()
    {
        pools.Publish("garage");
        var tenure = new RecordingTenure("garage", 1);
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        await unit.OnLostAsync(tenure);
        await unit.OnAcquiredAsync(tenure, stopped.Token);
        await hostKeys.ReconcileAsync(CancellationToken.None);

        unit.Holds("garage").Should().BeFalse();
        keys.Created.Should().Equal((PoolHostUnit.Kind, "garage"));
    }

    [Fact]
    public async Task A_key_acquired_after_the_session_ended_and_lost_before_its_end_is_left_to_the_library()
    {
        var tenure = new RecordingTenure("garage", 1) { LostBeforeEnd = true };

        await unit.OnAcquiredAsync(tenure, CancellationToken.None);

        unit.Holds("garage").Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_published_here_gets_its_host_key_created()
    {
        pools.Publish("garage");

        await hostKeys.ReconcileAsync(CancellationToken.None);

        keys.Created.Should().Equal((PoolHostUnit.Kind, "garage"));
    }

    [Fact]
    public async Task A_pool_whose_key_this_replica_holds_is_not_created_again()
    {
        pools.Publish("garage");
        await unit.OnAcquiredAsync(new RecordingTenure("garage", 1), CancellationToken.None);

        await hostKeys.ReconcileAsync(CancellationToken.None);

        keys.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task The_key_of_a_pool_whose_session_ended_here_is_ended_and_not_created_again()
    {
        pools.Publish("garage");
        var tenure = new RecordingTenure("garage", 1);
        await unit.OnAcquiredAsync(tenure, CancellationToken.None);
        pools.Unpublish("garage");

        await hostKeys.ReconcileAsync(CancellationToken.None);

        tenure.Ended.Should().BeTrue();
        keys.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_key_that_was_lost_before_its_end_is_left_and_the_other_pools_are_still_reconciled()
    {
        pools.Publish("garage");
        var lost = new RecordingTenure("garage", 1) { LostBeforeEnd = true };
        await unit.OnAcquiredAsync(lost, CancellationToken.None);
        pools.Unpublish("garage");
        pools.Publish("attic");

        await hostKeys.ReconcileAsync(CancellationToken.None);

        keys.Created.Should().Equal((PoolHostUnit.Kind, "attic"));
    }

    [Fact]
    public async Task A_creation_the_database_did_not_answer_is_asked_again_on_the_next_pass()
    {
        pools.Publish("garage");
        keys.Fail = true;
        await hostKeys.ReconcileAsync(CancellationToken.None);
        keys.Fail = false;

        await hostKeys.ReconcileAsync(CancellationToken.None);

        keys.Created.Should().Equal((PoolHostUnit.Kind, "garage"), (PoolHostUnit.Kind, "garage"));
    }

    [Fact]
    public async Task A_publication_creates_the_key_without_waiting_for_the_next_pass()
    {
        await hostKeys.StartAsync(CancellationToken.None);
        try
        {
            var created = keys.NextCreation();
            pools.Publish("garage");

            (await created.WaitAsync(Bound)).Should().Be("garage");
        }
        finally
        {
            await hostKeys.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_pass_on_the_interval_creates_a_key_an_earlier_pass_could_not()
    {
        keys.Fail = true;
        await hostKeys.StartAsync(CancellationToken.None);
        try
        {
            var failed = keys.NextCreation();
            pools.Publish("garage");
            await failed.WaitAsync(Bound);
            keys.Fail = false;
            var created = keys.NextCreation();

            time.Advance(PoolHostKeys.Interval);

            (await created.WaitAsync(Bound)).Should().Be("garage");
            keys.Succeeded.Should().Equal("garage");
        }
        finally
        {
            await hostKeys.StopAsync(CancellationToken.None);
        }
    }

    private sealed class LocalPools : IPoolPublications, IPoolReplicas
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, PoolReplica> published = new(StringComparer.Ordinal);
        private Action<PoolReplica>? observer;

        public IReadOnlyList<PoolReplica> Published
        {
            get
            {
                lock (gate)
                {
                    return [.. published.Values];
                }
            }
        }

        public void Publish(string poolId)
        {
            var replica = new PoolReplica(poolId, PoolReplicaId.New(), 4242, Substitute.For<IPoolCaller>(), CancellationToken.None);
            Action<PoolReplica>? notify;
            lock (gate)
            {
                published[poolId] = replica;
                notify = observer;
            }

            notify?.Invoke(replica);
        }

        public void Unpublish(string poolId)
        {
            lock (gate)
            {
                published.Remove(poolId);
            }
        }

        public IDisposable Observe(Action<PoolReplica> onPublished)
        {
            lock (gate)
            {
                observer = onPublished;
            }

            return new Observation(this);
        }

        public PoolReplica? TryGetLocal(string poolId)
        {
            lock (gate)
            {
                return published.GetValueOrDefault(poolId);
            }
        }

        public PoolReplica? Find(PoolReplicaId replicaId) => throw new NotSupportedException();

        public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Abandon(PoolReplicaId replicaId, string reason) => throw new NotSupportedException();

        private sealed class Observation(LocalPools pools) : IDisposable
        {
            public void Dispose()
            {
                lock (pools.gate)
                {
                    pools.observer = null;
                }
            }
        }
    }

    private sealed class RecordingKeys : IKeyedResources
    {
        private readonly Lock gate = new();
        private readonly List<(string Kind, string Key)> created = [];
        private readonly List<string> succeeded = [];
        private TaskCompletionSource<string>? next;

        public volatile bool Fail;

        public IReadOnlyList<(string Kind, string Key)> Created
        {
            get
            {
                lock (gate)
                {
                    return [.. created];
                }
            }
        }

        public IReadOnlyList<string> Succeeded
        {
            get
            {
                lock (gate)
                {
                    return [.. succeeded];
                }
            }
        }

        public Task<string> NextCreation()
        {
            lock (gate)
            {
                next = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                return next.Task;
            }
        }

        public Task<CreateOutcome> CreateAsync(string kind, string key, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<string>? signal;
            var fail = Fail;
            lock (gate)
            {
                created.Add((kind, key));
                if (!fail)
                {
                    succeeded.Add(key);
                }

                signal = next;
                next = null;
            }

            signal?.TrySetResult(key);
            return fail
                ? Task.FromException<CreateOutcome>(new TimeoutException("The database did not answer."))
                : Task.FromResult(CreateOutcome.Created);
        }

        public Task<bool> CleanUpAsync(string kind, string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingTenure(string poolId, long token) : OwnedContext
    {
        public bool Ended { get; private set; }

        public bool LostBeforeEnd { get; init; }

        public override string Kind => PoolHostUnit.Kind;

        public override string Key => poolId;

        public override long Token => token;

        public override IGeneration Configuration => throw new NotSupportedException();

        public override void EnsureOwner()
        {
        }

        public override Task EndAsync(CancellationToken cancellationToken = default)
        {
            if (LostBeforeEnd)
            {
                throw new OwnershipLostException();
            }

            Ended = true;
            return Task.CompletedTask;
        }
    }
}
