using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseJobHandlerTests
{
    private static readonly Guid Source = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly CollapseRequest Request = new(Guid.NewGuid(), "strip", [], ["plug-a", "plug-b"]);

    private readonly IDeviceModelGate gate = Substitute.For<IDeviceModelGate>();

    private readonly IPluginIssueRegistryFactory registries = Substitute.For<IPluginIssueRegistryFactory>();
    private readonly IPluginIssueRegistry issues = Substitute.For<IPluginIssueRegistry>();

    private readonly RecordingDefinitionAnnouncer definitions = new();
    private readonly RecordingSourceSwitches switches = new();

    private CollapseJobHandler Handler()
    {
        registries.Create(Request.PluginInstanceId).Returns(issues);
        return new CollapseJobHandler(gate, registries, switches, definitions, NullLogger<CollapseJobHandler>.Instance);
    }

    private static DeviceModelJob Job(string? options = null) => new(Guid.NewGuid(), DeviceModelJobKinds.Collapse, Source, Target,
        options ?? CollapseWithRehome.WriteRequest(Request), null, null, null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task The_job_collapses_into_whichever_device_owns_the_source_when_it_runs_and_reports_the_event()
    {
        var oldDevice = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        gate.ApplyDeferredCollapseAsync(Source, Arg.Any<CollapseRequest>(), Arg.Any<CancellationToken>()).Returns(
            new DeviceModelCollapseResult(Guid.NewGuid(), eventId, [oldDevice], [oldDevice],
                [new CollapseRemovedSource("plug-a", Guid.NewGuid())], []) { ExposureMovedFrom = [oldDevice] });

        var result = await Handler().HandleAsync(Job(), CancellationToken.None);

        result.Should().Be(eventId);
        await gate.Received(1).ApplyDeferredCollapseAsync(Source, Arg.Is<CollapseRequest>(request => request.ReplacedSourceIds.SequenceEqual(Request.ReplacedSourceIds)),
            Arg.Any<CancellationToken>());
        switches.Announced.Should().Equal(oldDevice);
    }

    [Fact]
    public async Task The_definition_of_the_device_that_took_over_the_labels_and_critical_keys_is_announced()
    {
        var newDevice = Guid.NewGuid();
        gate.ApplyDeferredCollapseAsync(Source, Arg.Any<CollapseRequest>(), Arg.Any<CancellationToken>()).Returns(
            new DeviceModelCollapseResult(newDevice, Guid.NewGuid(), [Guid.NewGuid()], [], [], []));

        await Handler().HandleAsync(Job(), CancellationToken.None);

        definitions.Announced.Should().Equal(newDevice);
    }

    [Fact]
    public async Task Each_replaced_source_loses_the_rejection_alert_it_left_open()
    {
        gate.ApplyDeferredCollapseAsync(Source, Arg.Any<CollapseRequest>(), Arg.Any<CancellationToken>()).Returns(
            new DeviceModelCollapseResult(Guid.NewGuid(), Guid.NewGuid(), [], [],
                [new CollapseRemovedSource("plug-a", Guid.NewGuid()), new CollapseRemovedSource("plug-b", Guid.NewGuid())], []));

        await Handler().HandleAsync(Job(), CancellationToken.None);

        await issues.Received(1).ClearIssueAsync("device.report_rejected", "plug-a", Arg.Any<CancellationToken>());
        await issues.Received(1).ClearIssueAsync("device.report_rejected", "plug-b", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_job_that_finds_nothing_left_to_replace_changes_and_announces_nothing()
    {
        gate.ApplyDeferredCollapseAsync(Source, Arg.Any<CollapseRequest>(), Arg.Any<CancellationToken>()).Returns((DeviceModelCollapseResult?)null);

        var result = await Handler().HandleAsync(Job(), CancellationToken.None);

        result.Should().BeNull();
        definitions.Announced.Should().BeEmpty();
        switches.Announced.Should().BeEmpty();
    }

    [Fact]
    public async Task A_job_without_a_readable_collapse_completes_instead_of_retrying_for_ever()
    {
        var result = await Handler().HandleAsync(Job("{}"), CancellationToken.None);

        result.Should().BeNull();
        await gate.DidNotReceiveWithAnyArgs().ApplyDeferredCollapseAsync(default, default!, default);
    }

    [Fact]
    public async Task A_gate_failure_propagates_so_the_job_is_retried()
    {
        gate.ApplyDeferredCollapseAsync(Source, Arg.Any<CollapseRequest>(), Arg.Any<CancellationToken>())
            .Returns<DeviceModelCollapseResult?>(_ => throw new InvalidOperationException("sources changed while locking"));

        var act = () => Handler().HandleAsync(Job(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
