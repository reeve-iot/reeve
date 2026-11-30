using AwesomeAssertions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Api.Tests;

public sealed class CompilationSweepListingTests
{
    private static WorkflowVersion Version(Guid workflowId, int number) =>
        new(Guid.NewGuid(), workflowId, number, "{}", null, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Each_workflow_gives_its_current_version_then_its_draft()
    {
        var published = Guid.NewGuid();
        var draftOnly = Guid.NewGuid();
        var current = Version(published, 1);
        var draft = Version(published, 2);
        var unpublished = Version(draftOnly, 1);

        var listing = CompilationSweepCommand.Listing([(published, current, draft), (draftOnly, null, unpublished)]).ToList();

        listing.Select(entry => (entry.WorkflowId, entry.Version)).Should().Equal(
            (published, current), (published, draft), (draftOnly, unpublished));
    }

    [Fact]
    public void A_draft_that_is_the_current_version_is_given_once()
    {
        var workflow = Guid.NewGuid();
        var version = Version(workflow, 1);

        CompilationSweepCommand.Listing([(workflow, version, version)]).Should().ContainSingle();
    }
}
