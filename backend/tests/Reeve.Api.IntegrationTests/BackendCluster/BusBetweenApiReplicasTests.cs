using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Realtime;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.BackendCluster;

[Collection("IntegrationTests")]
public sealed class BusBetweenApiReplicasTests(ReeveApiFactory factory)
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task A_message_published_on_one_replica_reaches_a_subscriber_on_the_other()
    {
        await using var second = factory.WithWebHostBuilder(_ => { });
        var channel = $"between-replicas-{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = second.Services.GetRequiredService<IClusterBus>().Subscribe<string>(channel, (message, _) =>
        {
            received.TrySetResult(message);
            return Task.CompletedTask;
        });

        await factory.Services.GetRequiredService<IClusterBus>().PublishAsync(channel, "hello from the first");

        (await received.Task.WaitAsync(Generous)).Should().Be("hello from the first");
    }

    [Fact]
    public async Task A_message_for_named_replicas_reaches_the_one_named()
    {
        await using var second = factory.WithWebHostBuilder(_ => { });
        var channel = $"between-replicas-{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bus = second.Services.GetRequiredService<IClusterBus>();
        using var subscription = factory.Services.GetRequiredService<IClusterBus>().Subscribe<string>(channel, (message, _) =>
        {
            received.TrySetResult(message);
            return Task.CompletedTask;
        });
        var first = factory.Services.GetRequiredService<IBackendReplicas>().Self.ReplicaId;

        await bus.PublishToAsync(["no-such-replica"], channel, "not for the first");
        await bus.PublishToAsync([first], channel, "for the first");

        (await received.Task.WaitAsync(Generous)).Should().Be("for the first");
    }

    [Fact]
    public async Task A_replica_told_over_the_link_that_another_has_no_clients_stops_relaying_to_it_until_told_otherwise()
    {
        await using var second = factory.WithWebHostBuilder(_ => { });
        var teller = second.Services.GetRequiredService<IBackendReplicas>().Self;
        var told = factory.Services.GetRequiredService<IBackendReplicas>().Self;
        var peers = factory.Services.GetRequiredService<HubPeers>();
        var requests = second.Services.GetRequiredService<IReplicaRequests>();
        var hub = $"between-replicas-{Guid.NewGuid():N}";
        await ListsAsync(factory.Services.GetRequiredService<IBackendReplicas>(), teller.ReplicaId);

        Task<ReplicaAnswer<HubAudienceHeard>> TellAsync(long revision, bool hasClients) =>
            requests.AskAsync<HubAudienceChanged, HubAudienceHeard>(
                told.ReplicaId,
                new HubAudienceChanged(teller.ReplicaId, teller.StartedAt, hub, revision, hasClients, told.StartedAt),
                Generous,
                TestContext.Current.CancellationToken);

        (await TellAsync(0, hasClients: false)).Should().BeOfType<ReplicaAnswer<HubAudienceHeard>.Answered>();
        peers.Listening(hub).Should().NotContain(teller.ReplicaId);

        (await TellAsync(1, hasClients: true)).Should().BeOfType<ReplicaAnswer<HubAudienceHeard>.Answered>();
        peers.Listening(hub).Should().Contain(teller.ReplicaId);
    }

    private static async Task ListsAsync(IBackendReplicas replicas, string replicaId)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Look()
        {
            if (replicas.Active.Any(replica => replica.ReplicaId == replicaId))
            {
                listed.TrySetResult();
            }
        }

        replicas.Changed += Look;
        try
        {
            Look();
            await listed.Task.WaitAsync(Generous);
        }
        finally
        {
            replicas.Changed -= Look;
        }
    }
}
