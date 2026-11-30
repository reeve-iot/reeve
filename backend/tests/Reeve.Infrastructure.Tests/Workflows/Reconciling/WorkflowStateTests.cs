using AwesomeAssertions;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Reconciling;

public sealed class WorkflowStateTests
{
    [Fact]
    public void Gone_since_names_the_ids_the_previous_state_had_and_this_one_lacks()
    {
        var gone = Guid.NewGuid();
        var retained = Guid.NewGuid();
        var previous = WorkflowState.Build([gone, retained]);
        var current = WorkflowState.Build([retained]);

        current.GoneSince(previous).Should().Equal(gone);
    }

    [Fact]
    public void A_first_load_has_nothing_gone()
    {
        var current = WorkflowState.Build([Guid.NewGuid()]);

        current.GoneSince(null).Should().BeEmpty();
    }

}
