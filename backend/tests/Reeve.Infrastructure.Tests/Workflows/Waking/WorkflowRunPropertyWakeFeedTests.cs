using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Waking;

public sealed class WorkflowRunPropertyWakeFeedTests
{
    private static readonly Guid Device = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");

    private static readonly Dictionary<string, CanonicalCapabilityStateValue?> Report = new(StringComparer.Ordinal)
    {
        ["thermostat.currentTemperature"] = new(CapabilityKind.Number, Number: 23),
    };

    [Fact]
    public async Task A_canonical_report_published_on_the_typed_feed_reaches_the_waker_until_the_feed_stops()
    {
        var waker = Substitute.For<IWorkflowRunWaker>();
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var hosted = new WorkflowRunPropertyWakeFeed(
            feed, waker, TestMatchGate.EveryDeviceVisible, NullLogger<WorkflowRunPropertyWakeFeed>.Instance);

        WaitingRun[] waiting = [new(Guid.NewGuid(), "thermostat.currentTemperature", 1, Guid.NewGuid())];

        await hosted.StartAsync(CancellationToken.None);
        await feed.PublishAsync(Snapshot(), Report, new(Guid.NewGuid(), 1, waiting), CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
        await feed.PublishAsync(Snapshot(), Report, new(Guid.NewGuid(), 2, []), CancellationToken.None);

        await waker.Received(1).ReportAsync(Device, Report, waiting, TestMatchGate.EveryDeviceVisible, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wake_that_fails_is_logged_and_never_thrown_into_the_feed()
    {
        var waker = Substitute.For<IWorkflowRunWaker>();
        waker.ReportAsync(default, default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromException<int>(new InvalidOperationException("the parked runs could not be read")));
        var logger = new RecordingLogger<WorkflowRunPropertyWakeFeed>();
        var hosted = new WorkflowRunPropertyWakeFeed(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            waker, TestMatchGate.EveryDeviceVisible, logger);

        var handling = () => hosted.OnStateAsync(Snapshot(), Report, new(Guid.NewGuid(), 1, []), CancellationToken.None);

        await handling.Should().NotThrowAsync();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(Device.ToString());
    }

    private static TypedDeviceSnapshot Snapshot() => new(
        Device, "source", "Thermostat", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch);
}
