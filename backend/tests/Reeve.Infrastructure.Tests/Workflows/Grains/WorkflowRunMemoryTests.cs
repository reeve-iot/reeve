using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunMemoryTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 4, 3, 2, 1, TimeSpan.Zero);

    private readonly WorkflowRunMemory memory = new();

    [Fact]
    public void A_commit_is_remembered_with_the_image_it_wrote()
    {
        memory.Read(new MachineRunSnapshot(Row(MachineRunState.Running), [1], "{}"));
        var ended = Row(MachineRunState.Finished);

        memory.Committed(Commit([2]), new MachineRunCommitResult.Committed(ended, true));

        memory.Latest!.Row.Should().Be(ended);
        memory.Latest.Image.Should().Equal(2);
    }

    [Fact]
    public void A_wake_that_got_no_place_leaves_the_run_parked_as_it_is_stored()
    {
        memory.Read(new MachineRunSnapshot(Row(MachineRunState.Parked), [1], "{}"));
        var parked = Row(MachineRunState.Parked);

        memory.Committed(Commit([2]), new MachineRunCommitResult.PlaceTaken(parked));

        memory.Latest!.Row.Should().Be(parked);
        memory.Latest.Image.Should().Equal(1);
    }

    [Fact]
    public void A_commit_that_lost_to_another_writer_leaves_nothing_to_answer_from()
    {
        memory.Read(new MachineRunSnapshot(Row(MachineRunState.Running), [1], "{}"));

        memory.Committed(Commit([2]), new MachineRunCommitResult.Conflict(Row(MachineRunState.Finished)));

        memory.Latest.Should().BeNull();
    }

    [Fact]
    public void An_ending_reaches_the_caller_on_another_silo()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var ending = WorkflowRunEnding.Of(new StoredRun(Row(MachineRunState.Finished), [1, 2, 3]));

        serializer.Deserialize<WorkflowRunEnding>(serializer.SerializeToArray(ending))
            .Should().BeOfType<WorkflowRunEnding>().Which.Image.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData(MachineRunState.Running, true, 3)]
    [InlineData(MachineRunState.Finished, false, 3)]
    [InlineData(MachineRunState.Finished, true, 1024 * 1024)]
    public void A_run_that_goes_on_that_never_got_a_place_or_that_is_large_has_no_ending_to_hand_over(
        MachineRunState state, bool granted, int size)
    {
        var row = Row(state) with { GrantedAt = granted ? At : null };

        WorkflowRunEnding.Of(new StoredRun(row, new byte[size])).Should().BeNull();
    }

    private static MachineRunCommit Commit(byte[] image) =>
        new(Guid.NewGuid(), 1, image, new MachineRunTarget.Running(), null, At);

    private static MachineRunRow Row(MachineRunState state) => new(
        Guid.NewGuid(), Guid.NewGuid(), state, null, null, 3, 2, 7, Guid.NewGuid(), null, WorkflowStartKind.Manual,
        WorkflowTraceMode.Full, true, At, At, null);
}
