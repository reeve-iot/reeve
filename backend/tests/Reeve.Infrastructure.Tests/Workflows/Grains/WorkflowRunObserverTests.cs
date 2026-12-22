#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunObserverTests
{
    private readonly RecordingLogger logger = new();

    [Fact]
    public async Task An_image_above_the_threshold_is_warned_about_once_for_the_activation()
    {
        var observer = new WorkflowRunObserver(100, logger);
        var committed = Committed(101);

        await observer.CommittedAsync(committed, CancellationToken.None);
        await observer.CommittedAsync(Committed(500), CancellationToken.None);

        var warning = logger.Entries.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().Contain("101").And.Contain("100").And.Contain(committed.Row.ExecutionId.ToString())
            .And.Contain(committed.Row.WorkflowId.ToString()).And.Contain(WorkflowRunObserver.WarningSetting);
    }

    [Fact]
    public async Task An_image_at_the_threshold_is_not_warned_about_and_the_workflow_is_remembered()
    {
        var observer = new WorkflowRunObserver(100, logger);
        var committed = Committed(100);

        await observer.CommittedAsync(committed, CancellationToken.None);

        logger.Entries.Should().BeEmpty();
        observer.WorkflowId.Should().Be(committed.Row.WorkflowId);
    }

    private static MachineRunCommitted Committed(int bytes) => new(
        new MachineRunRow(
            Guid.NewGuid(), Guid.NewGuid(), MachineRunState.Running, null, null, 1, 0, 1, Guid.NewGuid(), null,
            WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null),
        [], bytes, false);
}
