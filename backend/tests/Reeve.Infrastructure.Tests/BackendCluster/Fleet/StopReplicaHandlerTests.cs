using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster.Fleet;

namespace Reeve.Infrastructure.Tests.BackendCluster.Fleet;

public sealed class StopReplicaHandlerTests
{
    [Fact]
    public async Task The_replica_accepts_the_stop_before_its_host_stops()
    {
        var time = new FakeTimeProvider();
        var stopped = new TaskCompletionSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.When(host => host.StopApplication()).Do(_ => stopped.TrySetResult());
        var handler = new StopReplicaHandler(lifetime, time, NullLogger<StopReplicaHandler>.Instance);

        (await handler.HandleAsync(new StopReplica("admin"), CancellationToken.None)).Should().NotBeNull();
        lifetime.DidNotReceive().StopApplication();

        time.Advance(TimeSpan.FromSeconds(1));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        lifetime.Received(1).StopApplication();
    }
}
