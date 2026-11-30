using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows;

public sealed class BlockIdempotencyDefaultTests
{
    private sealed class SaysNothingAboutReplay : IWorkflowBlockFactory
    {
        public string BlockTypeId => "test-block";
        public string DisplayName => "Test Block";
        public string Description => "A factory that does not mention idempotency at all.";
        public string Category => "Test";

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
    }

    [Fact]
    public void A_factory_that_never_mentions_replay_is_read_as_one_that_must_not_be_replayed()
    {
        IWorkflowBlockFactory factory = new SaysNothingAboutReplay();

        factory.IsIdempotent.Should().BeFalse(
            "the default interface member is the safe answer: only an author who guarantees a safe restart "
            + "opts in, and recovery reads this to decide whether a claimed run may be played again at all");
    }
}
