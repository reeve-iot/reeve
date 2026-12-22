using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class RememberedRefusalsTests
{
    private readonly FakeTimeProvider time = new();
    private readonly RememberedRefusals refusals;

    public RememberedRefusalsTests() => refusals = new RememberedRefusals(time);

    [Fact]
    public void A_refusal_is_answered_until_it_is_five_minutes_old()
    {
        var executionId = Guid.NewGuid();
        var refusal = new WorkflowStartAnswer.Refused("skipped", "reason");

        refusals.Remember(executionId, refusal);
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        refusals.Find(executionId).Should().Be(refusal);
        time.Advance(TimeSpan.FromSeconds(1));

        refusals.Find(executionId).Should().BeNull();
    }

    [Fact]
    public void A_run_that_was_not_refused_has_no_refusal()
    {
        refusals.Remember(Guid.NewGuid(), new WorkflowStartAnswer.Refused("skipped", "reason"));

        refusals.Find(Guid.NewGuid()).Should().BeNull();
    }
}
