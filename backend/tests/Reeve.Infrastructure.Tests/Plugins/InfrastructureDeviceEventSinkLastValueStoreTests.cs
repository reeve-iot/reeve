using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkLastValueStoreTests
{
    [Fact]
    public async Task Resolves_the_registered_store_once_without_cluster_topology()
    {
        var store = Substitute.For<ITelemetryLastValueStore>();
        var clock = Substitute.For<ISystemClock>();
        var services = new ServiceCollection();
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
        services.AddGateAnnouncementFakes();
        services.AddSingleton<ITelemetryLastValueStore>(store);
        services.AddSingleton(clock);
        services.AddSingleton<ISystemClock>(clock);
        services.AddIngestViewCaching();
        using var provider = services.BuildServiceProvider();
        await using var sink = new InfrastructureDeviceEventSink(
            Guid.NewGuid(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        var sourceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        store.ReadAsync(Arg.Any<IReadOnlyCollection<TelemetrySeriesKey>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue>>(
                new Dictionary<TelemetrySeriesKey, TelemetryLastValue>()));
        var reading = new TelemetryReading(
            new TelemetrySeriesKey(sourceId, "power"), deviceId, TelemetryValueKind.Number,
            "5", 5, null, null, null, DateTimeOffset.UtcNow, null);

        (await sink.PlanTelemetryBatchAsync(
            provider, [reading], new HashSet<(Guid, string)>(), CancellationToken.None)).Rows.Should().HaveCount(1);
        await store.Received(1).ReadAsync(
            Arg.Is<IReadOnlyCollection<TelemetrySeriesKey>>(series => series.Contains(new TelemetrySeriesKey(sourceId, "power"))),
            Arg.Any<CancellationToken>());
    }
}
