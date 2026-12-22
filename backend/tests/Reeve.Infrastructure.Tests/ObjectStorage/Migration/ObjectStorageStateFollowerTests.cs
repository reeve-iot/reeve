using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageStateFollowerTests
{
    private readonly FakeClusterBus bus = new();
    private readonly FakeTimeProvider time = new();
    private readonly SemaphoreSlim loaded = new(0);
    private readonly ObjectStorageStateCache states;
    private readonly ObjectStorageStateFollower follower;
    private volatile string stored = "db";
    private volatile bool databaseAway;

    public ObjectStorageStateFollowerTests()
    {
        states = new ObjectStorageStateCache(_ =>
        {
            loaded.Release();
            return databaseAway
                ? Task.FromException<ObjectStorageState>(new InvalidOperationException("the database is away"))
                : Task.FromResult(new ObjectStorageState(stored, null, null));
        });
        follower = new ObjectStorageStateFollower(states, bus, time, NullLogger<ObjectStorageStateFollower>.Instance);
    }

    [Fact]
    public async Task A_message_from_another_replica_reloads_the_state()
    {
        states.Get().ActiveBackend.Should().Be("db");
        await StartAsync();
        stored = "fs";

        await bus.DeliverAsync(ClusterChannels.ObjectStorageStateChanged, new ClusterSignal());

        states.Get().ActiveBackend.Should().Be("fs");
        await follower.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_restored_connection_reloads_the_state_because_messages_may_be_lost()
    {
        states.Get();
        await StartAsync();
        stored = "fs";

        await bus.TriggerReconcileAsync(ClusterChannels.ObjectStorageStateChanged);

        states.Get().ActiveBackend.Should().Be("fs");
        await follower.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_reload_that_failed_is_repeated_until_it_succeeds()
    {
        states.Get();
        await loaded.WaitAsync();
        await StartAsync();

        databaseAway = true;
        await bus.DeliverAsync(ClusterChannels.ObjectStorageStateChanged, new ClusterSignal());
        await loaded.WaitAsync();
        await RetryUntilAsync(() => loaded.CurrentCount > 0);
        states.Get().ActiveBackend.Should().Be("db");

        databaseAway = false;
        stored = "fs";
        await RetryUntilAsync(() => states.Get().ActiveBackend == "fs");
        await follower.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_announcement_reloads_the_own_state_and_tells_the_other_replicas()
    {
        states.Get();
        stored = "fs";

        await follower.AnnounceAsync();

        states.Get().ActiveBackend.Should().Be("fs");
        bus.Published.Should().ContainSingle(message => message.Channel == ClusterChannels.ObjectStorageStateChanged);
    }

    [Fact]
    public async Task An_announcement_reaches_the_others_even_when_the_own_reload_fails()
    {
        databaseAway = true;

        await follower.AnnounceAsync();

        bus.Published.Should().ContainSingle(message => message.Channel == ClusterChannels.ObjectStorageStateChanged);
    }

    private async Task RetryUntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            time.Advance(ObjectStorageStateFollower.RetryInterval);
            await Task.Delay(10, limit.Token);
        }
    }

    private async Task StartAsync()
    {
        await follower.StartAsync(CancellationToken.None);
        SpinWait.SpinUntil(() => bus.HandlerCount(ClusterChannels.ObjectStorageStateChanged) == 1, TimeSpan.FromSeconds(30))
            .Should().BeTrue();
    }
}
