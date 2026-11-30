using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkDisposedTests
{
    [Fact]
    public async Task A_disposed_sink_refuses_device_writes_without_opening_a_scope()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        var sink = NewSink(scopes);
        await FluentActions.Awaiting(() => sink.DeviceRemovedAsync("source-1", CancellationToken.None))
            .Should().ThrowAsync<Exception>();
        scopes.Received().CreateScope();
        scopes.ClearReceivedCalls();

        await sink.DisposeAsync();
        await sink.DeviceRemovedAsync("source-1", CancellationToken.None);
        await sink.DeviceAvailabilityChangedAsync("source-1", online: true, CancellationToken.None);

        scopes.DidNotReceive().CreateScope();
    }

    private static InfrastructureDeviceEventSink NewSink(IServiceScopeFactory scopes)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.Zero));
        return new InfrastructureDeviceEventSink(
            Guid.NewGuid(),
            scopes,
            new DeviceIngestViewCache(
                (_, _) => Task.FromResult<DeviceIngestView?>(null),
                clock,
                new FakeClusterBus(),
                new DeviceIngestViewPending(),
                new InstalledDeviceState()),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }
}
