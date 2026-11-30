using System.Reflection;
using AwesomeAssertions;
using Reeve.Infrastructure.Workflows;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRunStateStoreFencingTests
{
    [Fact]
    public void The_host_ends_a_run_s_row_with_its_own_write_and_not_the_interface_s_default()
    {
        var map = typeof(WorkflowExecutionStateStore).GetInterfaceMap(typeof(IWorkflowRunStateStore));
        var index = Array.FindIndex(map.InterfaceMethods,
            method => method.Name == nameof(IWorkflowRunStateStore.CompleteIfOwnedAsync));

        index.Should().BeGreaterThanOrEqualTo(0, "the member is part of the interface this store implements");
        map.TargetMethods[index].DeclaringType.Should().Be(typeof(WorkflowExecutionStateStore),
            "a row ended through the interface's default body is ended a read and a write apart");
    }
}
