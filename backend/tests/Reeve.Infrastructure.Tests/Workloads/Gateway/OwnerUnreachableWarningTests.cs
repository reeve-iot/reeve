using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class OwnerUnreachableWarningTests
{
    private const string NoHost = "The plugin instance runs in the pool 'garage', which no replica hosts now.";

    private static readonly Guid WorkloadInstance = new("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Owner = new("55555555-5555-5555-5555-555555555555");

    private readonly IPluginDataFrameRouter router = Substitute.For<IPluginDataFrameRouter>();
    private readonly RecordingLogger<DevicePipelineWorkloadSessionSink> logger = new();
    private readonly DevicePipelineWorkloadSessionSink sink;

    public OwnerUnreachableWarningTests()
    {
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstance, Arg.Any<CancellationToken>()).Returns(new ValueTask<WorkloadIngestionTarget?>(
            new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), Owner, "acme/adapter", "wl-1")));
        router.IsInstanceLoaded(Owner).Returns(false);
        router.ResolveDataFrameIngestor(Owner).Returns((IAdapterDataFrameIngestor?)null);
        sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, router, TimeProvider.System);
    }

    private void Unreachable(string? reason) =>
        router.UnreachableAsync(Owner, Arg.Any<CancellationToken>()).Returns(new ValueTask<string?>(reason));

    private static DeviceStateMessage State() => new("dev-1", new Dictionary<string, object>());

    private static SessionEnvelope Data() => new("m1", SessionFrameType.Data, JsonSerializer.SerializeToElement("x"), "vendor.frame");

    private async Task SendAsync(string frame)
    {
        switch (frame)
        {
            case "snapshot":
                await sink.OnSnapshotAsync(WorkloadInstance, new SnapshotPayloadEnvelope([], [State()]));
                break;
            case "state":
                await sink.OnDeviceStateAsync(WorkloadInstance, State());
                break;
            case "discovery":
                await sink.OnDiscoveredDeviceAsync(WorkloadInstance, new DiscoveredDeviceMessage("dev-1", "acme"));
                break;
            default:
                await sink.OnDataAsync(WorkloadInstance, Data());
                break;
        }
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("state")]
    [InlineData("discovery")]
    [InlineData("data")]
    public async Task A_frame_for_an_owner_whose_pool_has_no_host_is_dropped_with_one_warning_that_names_the_missing_host(string frame)
    {
        Unreachable(NoHost);

        await SendAsync(frame);

        var warning = logger.Warnings.Should().ContainSingle().Subject;
        warning.Should().Contain(NoHost).And.NotContain("is not running");
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("state")]
    [InlineData("discovery")]
    public async Task A_frame_for_an_owner_that_another_host_runs_keeps_the_not_running_warning(string frame)
    {
        Unreachable(null);

        await SendAsync(frame);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("is not running");
    }

    [Theory]
    [InlineData("state")]
    [InlineData("data")]
    public async Task The_reason_is_asked_once_for_a_frame_type_however_many_frames_arrive(string frame)
    {
        Unreachable(NoHost);

        await SendAsync(frame);
        await SendAsync(frame);
        await SendAsync(frame);

        logger.Warnings.Should().ContainSingle();
        await router.Received(1).UnreachableAsync(Owner, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_data_frame_of_an_owner_without_an_ingestor_keeps_the_unclaimed_kind_warning_when_the_owner_is_reachable()
    {
        router.IsInstanceLoaded(Owner).Returns(true);
        Unreachable(null);

        await SendAsync("data");

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("has no IAdapterDataFrameIngestor");
    }
}
