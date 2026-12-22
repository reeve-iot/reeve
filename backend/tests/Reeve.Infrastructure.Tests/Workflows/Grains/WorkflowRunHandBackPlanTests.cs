#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunHandBackPlanTests
{
    private readonly MachineRunDelivery first = new("k", 1);
    private readonly MachineRunDelivery second = new("k", 1);

    [Fact]
    public void Nothing_queued_and_no_cancel_is_no_hand_back()
    {
        var plan = WorkflowRunHandBackPlan.For([], cancelPending: false, afterLost: false, Set());

        plan.HandBack.Should().BeNull();
        plan.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void A_pending_cancel_alone_is_handed_back()
    {
        var plan = WorkflowRunHandBackPlan.For([], cancelPending: true, afterLost: false, Set());

        plan.HandBack!.CancelPending.Should().BeTrue();
        plan.HandBack.Undelivered.Should().BeEmpty();
    }

    [Fact]
    public void A_delivery_this_activation_got_after_a_lost_one_is_dropped_when_it_is_lost_again()
    {
        var plan = WorkflowRunHandBackPlan.For([first, second], cancelPending: false, afterLost: true, Set(first));

        plan.Dropped.Should().ContainSingle().Which.Should().BeSameAs(first);
        plan.HandBack!.Undelivered.Should().ContainSingle();
        plan.HandBack.AfterLost.Should().BeTrue();
    }

    [Fact]
    public void A_move_or_a_stop_drops_nothing()
    {
        var plan = WorkflowRunHandBackPlan.For([first], cancelPending: false, afterLost: false, Set(first));

        plan.Dropped.Should().BeEmpty();
        plan.HandBack!.Undelivered.Should().ContainSingle();
        plan.HandBack.AfterLost.Should().BeFalse();
    }

    [Fact]
    public void A_lost_activation_whose_only_delivery_is_dropped_hands_nothing_back()
    {
        var plan = WorkflowRunHandBackPlan.For([first], cancelPending: false, afterLost: true, Set(first));

        plan.HandBack.Should().BeNull();
    }

    [Fact]
    public void A_delivery_keeps_its_data_as_json_and_its_variables_as_they_are()
    {
        var delivery = new MachineRunDelivery(
            "device", 4,
            new Dictionary<string, object?> { ["state"] = "on", ["level"] = 7, ["nested"] = new[] { 1, 2 } },
            new Dictionary<string, object?> { ["value"] = 2.5, ["flag"] = true });

        var back = WorkflowRunDeliveries.ToKernel(WorkflowRunDeliveries.ToGrain(delivery));

        back.Key.Should().Be("device");
        back.WaitSequence.Should().Be(4);
        JsonSerializer.Serialize(back.Data).Should().Be("""{"state":"on","level":7,"nested":[1,2]}""");
        back.Variables.Should().BeEquivalentTo(delivery.Variables);
    }

    [Fact]
    public void A_delivery_without_data_and_variables_stays_without_them()
    {
        var back = WorkflowRunDeliveries.ToKernel(WorkflowRunDeliveries.ToGrain(first));

        back.Data.Should().BeNull();
        back.Variables.Should().BeNull();
    }

    [Theory]
    [InlineData(65_535, false)]
    [InlineData(65_536, true)]
    [InlineData(1_073_741_824, true)]
    [InlineData(1_073_741_825, false)]
    public void The_image_warning_size_has_a_range(int bytes, bool accepted)
    {
        var options = new WorkflowEngineOptions();

        var set = () => options.RunImageWarningBytes = bytes;

        if (accepted)
        {
            set.Should().NotThrow();
        }
        else
        {
            set.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*RunImageWarningBytes*");
        }
    }

    private static HashSet<MachineRunDelivery> Set(params MachineRunDelivery[] deliveries)
    {
        var set = new HashSet<MachineRunDelivery>(ReferenceEqualityComparer.Instance);
        set.UnionWith(deliveries);
        return set;
    }
}
