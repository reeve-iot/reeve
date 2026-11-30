using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationAppendHintsTests : IDisposable
{
    private readonly FakeClusterBus _bus = new();
    private readonly ObservationMeterProbe _probe = new();

    public void Dispose() => _probe.Dispose();

    [Fact]
    public void A_polling_deployment_publishes_no_hint()
    {
        Hints(_bus, ObservationReaderMode.Polling).Appended(Guid.NewGuid(), ObservationTestTelemetry.Workload);

        _bus.Published.Should().BeEmpty("no reader of this deployment waits on a hint");
        _probe.Total(ObservationMetrics.HintsPublishedTotal).Should().Be(0);
    }

    [Theory]
    [InlineData(ObservationReaderMode.Interrupt)]
    [InlineData(ObservationReaderMode.Adaptive)]
    public void A_deployment_whose_readers_wait_on_hints_publishes_the_instance_on_the_observation_channel(
        ObservationReaderMode mode)
    {
        var instance = Guid.NewGuid();

        Hints(_bus, mode).Appended(instance, ObservationTestTelemetry.Workload);

        _bus.Published.Should().ContainSingle();
        _bus.Published[0].Channel.Should().Be(ClusterChannels.ObservationAppended);
        _bus.Published[0].Payload.Should().Be(new ObservationAppendedHint(instance));
        _probe.Total(ObservationMetrics.HintsPublishedTotal).Should().Be(1);
    }

    [Fact]
    public void A_bus_that_fails_costs_the_hint_and_never_the_caller()
    {
        var bus = Substitute.For<IClusterBus>();
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<ObservationAppendedHint>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("broker gone")));

        var append = () => Hints(bus, ObservationReaderMode.Interrupt).Appended(Guid.NewGuid(), ObservationTestTelemetry.Workload);

        append.Should().NotThrow();
        _probe.Total(ObservationMetrics.HintsPublishedTotal).Should().Be(0, "a publish that faulted is not counted");
    }

    [Fact]
    public void A_bus_that_throws_before_returning_a_task_costs_the_hint_and_never_the_caller()
    {
        var bus = Substitute.For<IClusterBus>();
        bus.PublishAsync(Arg.Any<string>(), Arg.Any<ObservationAppendedHint>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("serializer refused"));

        var append = () => Hints(bus, ObservationReaderMode.Interrupt).Appended(Guid.NewGuid(), ObservationTestTelemetry.Workload);

        append.Should().NotThrow("the append has committed; a hint that cannot leave must not undo that for the caller");
        _probe.Total(ObservationMetrics.HintsPublishedTotal).Should().Be(0);
    }

    private ObservationAppendHints Hints(IClusterBus bus, ObservationReaderMode mode) =>
        new(bus, Options.Create(new WorkloadObservationReplicationOptions { ReaderMode = mode }), _probe.Metrics,
            NullLogger<ObservationAppendHints>.Instance);
}
