#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunMissedSignalsTests
{
    private readonly WorkflowRunMissedSignals missed = new();
    private readonly MachineRunDelivery queued = new("queued", 1);
    private readonly MachineRunDelivery refused = new("refused", 1);

    [Fact]
    public void Nothing_missed_leaves_the_hand_over_as_the_kernel_answered_it()
    {
        var (undelivered, cancelPending) = missed.Merge([queued], cancelPending: false);

        missed.Any.Should().BeFalse();
        undelivered.Should().Equal(queued);
        cancelPending.Should().BeFalse();
    }

    [Fact]
    public void A_refused_delivery_follows_the_queued_ones()
    {
        missed.Delivery(refused);

        var (undelivered, cancelPending) = missed.Merge([queued], cancelPending: false);

        missed.Any.Should().BeTrue();
        undelivered.Should().Equal(queued, refused);
        cancelPending.Should().BeFalse();
    }

    [Fact]
    public void A_refused_cancel_is_pending_and_a_pending_one_stays_so()
    {
        missed.Cancel();

        missed.Any.Should().BeTrue();
        missed.Merge([], cancelPending: false).CancelPending.Should().BeTrue();
        new WorkflowRunMissedSignals().Merge([], cancelPending: true).CancelPending.Should().BeTrue();
    }

    [Fact]
    public void A_new_step_forgets_what_was_missed()
    {
        missed.Cancel();
        missed.Delivery(refused);

        missed.Clear();

        missed.Any.Should().BeFalse();
        var (undelivered, cancelPending) = missed.Merge([], cancelPending: false);
        undelivered.Should().BeEmpty();
        cancelPending.Should().BeFalse();
    }
}
