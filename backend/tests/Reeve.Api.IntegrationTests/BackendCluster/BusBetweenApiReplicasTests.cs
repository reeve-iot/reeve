using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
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
}
