using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunStartSerializationTests
{
    [Fact]
    public void A_start_reaches_the_workflow_on_another_silo_as_the_front_door_admitted_it()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var workflowId = Guid.NewGuid();
        var admission = new MachineRunAdmission(
            Guid.NewGuid(), workflowId, [1, 2, 3], """{"cursor":1}""", Guid.NewGuid(), Guid.NewGuid(),
            WorkflowStartKind.Trigger, WorkflowTraceMode.Errors, true,
            new DateTimeOffset(2031, 5, 4, 3, 2, 1, TimeSpan.Zero),
            [new MachineRunPin(workflowId, Guid.NewGuid()), new MachineRunPin(Guid.NewGuid(), Guid.NewGuid())]);

        var received = serializer.Deserialize<WorkflowRunStart>(
            serializer.SerializeToArray(WorkflowRunStart.Of(admission, debugged: true, awaited: true)));

        received.Debugged.Should().BeTrue();
        received.Awaited.Should().BeTrue();
        received.AdmissionTo(workflowId).Should().BeEquivalentTo(admission);
    }
}
