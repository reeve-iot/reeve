using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceTests
{
    [Fact]
    public async Task Dispose_unloads_the_load_context_when_the_host_services_fail_to_dispose()
    {
        var context = new PoolPluginLoadContext(PoolFixtureAssemblies.PathOf("PluginForPool"), "pool-instance-test");
        var unloaded = false;
        context.Unloading += _ => unloaded = true;
        var slot = new PoolInstanceSlot(Guid.NewGuid(), _ => { });
        var instance = new PoolInstance(slot.InstanceId, new StubPlugin(), context, new FailingServices(), slot);
        slot.Publish(instance);
        var ticket = slot.BeginDispose()!;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => instance.DisposeAsync(ticket.Call, CancellationToken.None));

        failure.Message.Should().Be("services refused");
        unloaded.Should().BeTrue();
    }

    private sealed class FailingServices : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("services refused");
    }

    private sealed class StubPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
