using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationSingleCopyTests
{
    private static readonly Guid WorkloadInstanceId = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();

    private static async Task<ObservationOptIn> OptInAsync(bool singleCopy)
    {
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(new HashSet<string> { "reading" });
        consumer.ObservedTelemetry.Returns(ObservedTelemetry.None);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.IsSingleCopy(Owner).Returns(singleCopy);
        router.IsInstanceLoaded(Owner).Returns(true);
        router.ResolveObservationConsumer(Owner).Returns(consumer);
        router.GetPluginVersion(Owner).Returns("1.0.0");
        var targets = Substitute.For<IWorkloadDeviceIngestionResolver>();
        targets.ResolveTargetAsync(WorkloadInstanceId, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
            new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), Owner, "acme/adapter", "wl-1")));
        var resolver = new ObservationOptInResolver(
            ObservationReplicationTestMode.Create(true), targets, router, Microsoft.Extensions.Logging.Abstractions.NullLogger<ObservationOptInResolver>.Instance);

        return await resolver.ResolveAsync(WorkloadInstanceId, CancellationToken.None);
    }

    [Fact]
    public async Task The_owner_of_a_plugin_with_one_copy_opts_into_nothing_although_replication_is_enabled()
    {
        (await OptInAsync(singleCopy: true)).IsOff.Should().BeTrue();
    }

    [Fact]
    public async Task An_owner_that_is_not_a_single_copy_keeps_its_opt_in()
    {
        (await OptInAsync(singleCopy: false)).IsOff.Should().BeFalse();
    }
}
