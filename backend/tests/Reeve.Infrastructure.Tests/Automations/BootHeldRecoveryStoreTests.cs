using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class BootHeldRecoveryStoreTests
{
    private static readonly WorkflowRunRecoveryClaim Claim = new()
    {
        AbandonedAfter = TimeSpan.FromMinutes(5),
        BatchSize = 10,
        ClaimedByReplicaId = "replica-live",
    };

    private readonly IWorkflowRunRecoveryStore inner = Substitute.For<IWorkflowRunRecoveryStore>();
    private readonly Hold hold = new();

    [Fact]
    public async Task No_abandoned_run_is_claimed_while_the_boot_hold_holds()
    {
        hold.IsHolding = true;
        var store = new BootHeldRecoveryStore(inner, hold);

        var claimed = await store.ClaimAbandonedRunsAsync(Claim, CancellationToken.None);

        claimed.Should().BeEmpty();
        await inner.DidNotReceiveWithAnyArgs().ClaimAbandonedRunsAsync(default!, default);
    }

    [Fact]
    public async Task Claims_reach_the_inner_store_once_the_hold_ended()
    {
        var row = new WorkflowRunStateRow
        {
            ExecutionId = Guid.NewGuid(),
            WorkflowId = Guid.NewGuid(),
            WorkflowVersion = 1,
            Status = WorkflowRunStateStatus.Running,
            VariablesJson = "{}",
        };
        inner.ClaimAbandonedRunsAsync(Claim, Arg.Any<CancellationToken>()).Returns([row]);
        hold.IsHolding = true;
        var store = new BootHeldRecoveryStore(inner, hold);
        (await store.ClaimAbandonedRunsAsync(Claim, CancellationToken.None)).Should().BeEmpty();

        hold.IsHolding = false;
        var claimed = await store.ClaimAbandonedRunsAsync(Claim, CancellationToken.None);

        claimed.Should().ContainSingle().Which.Should().BeSameAs(row);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewal_always_reaches_the_inner_store(bool holding)
    {
        var executionId = Guid.NewGuid();
        inner.RenewClaimAsync(executionId, "replica-live", Arg.Any<CancellationToken>()).Returns(true);
        hold.IsHolding = holding;

        var renewed = await new BootHeldRecoveryStore(inner, hold).RenewClaimAsync(executionId, "replica-live", CancellationToken.None);

        renewed.Should().BeTrue();
    }

    private sealed class Hold : IWorkflowBootHold
    {
        public bool IsHolding { get; set; }
    }
}
