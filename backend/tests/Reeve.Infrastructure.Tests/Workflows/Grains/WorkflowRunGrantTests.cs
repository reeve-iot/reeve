using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunGrantTests : IDisposable
{
    private readonly ServiceProvider services = new ServiceCollection().AddSerializer().BuildServiceProvider();

    private Serializer<WorkflowRunGrant> Serializer => services.GetRequiredService<Serializer<WorkflowRunGrant>>();

    public void Dispose()
    {
        WorkflowRunGrantMark.Remove();
        services.Dispose();
    }

    [Fact]
    public void A_grant_reaches_the_run_on_another_silo_as_the_store_answered_it_and_only_once()
    {
        var granted = Granted([1, 2, 3]);

        WorkflowRunGrantMark.Set(Serializer, granted);

        WorkflowRunGrantMark.Take(Serializer).Should().BeEquivalentTo(granted);
        WorkflowRunGrantMark.Take(Serializer).Should().BeNull();
    }

    [Fact]
    public void A_large_image_is_left_for_the_run_to_read_and_takes_an_earlier_grant_with_it()
    {
        WorkflowRunGrantMark.Set(Serializer, Granted([1]));

        WorkflowRunGrantMark.Set(Serializer, Granted(new byte[1024 * 1024]));

        WorkflowRunGrantMark.Take(Serializer).Should().BeNull();
    }

    private static MachineRunSnapshot Granted(byte[] image)
    {
        var at = new DateTimeOffset(2031, 5, 4, 3, 2, 1, TimeSpan.Zero);
        var row = new MachineRunRow(
            Guid.NewGuid(), Guid.NewGuid(), MachineRunState.Running, MachineRunParkedKind.Sleep, MachineRunOutcome.Failed, 3, 2, 7,
            Guid.NewGuid(), Guid.NewGuid(), WorkflowStartKind.Trigger, WorkflowTraceMode.Errors, true, at, at.AddSeconds(1), at.AddSeconds(2))
        {
            UpdatedAt = at.AddSeconds(3),
            RootVersionId = Guid.NewGuid(),
        };
        return new MachineRunSnapshot(row, image, """{"cursor":1}""");
    }
}
