#pragma warning disable RWMACHINE001

using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Starts;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowStartCommandTests
{
    [Theory]
    [InlineData(false, false, WorkflowStartKind.Manual)]
    [InlineData(false, true, WorkflowStartKind.Trigger)]
    [InlineData(true, false, WorkflowStartKind.SubWorkflow)]
    [InlineData(true, true, WorkflowStartKind.SubWorkflow)]
    public void The_door_is_read_from_the_parent_and_then_the_fire(bool hasParent, bool hasFire, WorkflowStartKind kind)
    {
        var command = new WorkflowStartCommand(Guid.NewGuid())
        {
            ParentExecutionId = hasParent ? Guid.NewGuid() : null,
            Fire = hasFire ? new WorkflowFire() : null,
        };

        command.Kind.Should().Be(kind);
    }

    [Fact]
    public void The_host_is_asked_about_the_fire_and_the_depth_the_start_has()
    {
        var command = new WorkflowStartCommand(Guid.NewGuid())
        {
            Fire = new WorkflowFire { AutomationId = Guid.NewGuid(), TriggerId = Guid.NewGuid() },
            ParentExecutionId = Guid.NewGuid(),
            StartChain = [Guid.NewGuid(), Guid.NewGuid()],
        };
        var versionId = Guid.NewGuid();

        command.RequestFor(versionId).Should().Be(
            new WorkflowStartRequest(command.WorkflowId, versionId, WorkflowStartKind.SubWorkflow)
            {
                ParentExecutionId = command.ParentExecutionId,
                AutomationId = command.Fire.AutomationId,
                TriggerId = command.Fire.TriggerId,
                CallDepth = 2,
            });
    }
}
