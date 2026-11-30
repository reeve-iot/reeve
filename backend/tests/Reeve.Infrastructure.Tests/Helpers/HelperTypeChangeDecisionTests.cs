using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperTypeChangeDecisionTests
{
    private static DependentVersionFacts Version(
        string workflow = "Heating",
        bool current = true,
        bool draft = false,
        bool reads = true,
        bool writes = false,
        string[]? diagnostics = null,
        bool unanswered = false,
        int runs = 0,
        int suspensions = 0,
        bool increments = false,
        bool waits = false) =>
        new(Guid.NewGuid(), Guid.NewGuid(), workflow, 3, current, draft, reads, writes,
            diagnostics ?? [], unanswered, runs, suspensions, increments, waits);

    private static IReadOnlyList<HelperTypeChangeBlocker> Decide(
        IEnumerable<DependentVersionFacts> versions, IEnumerable<ReadingHelperFacts>? readers = null,
        bool termChanges = true, IEnumerable<string>? unreadable = null, IEnumerable<ComparingTriggerFacts>? triggers = null) =>
        HelperTypeChangeDecision.Decide(versions.ToList(), (readers ?? []).ToList(), termChanges, unreadable?.ToList(), triggers?.ToList());

    [Fact]
    public void A_change_nothing_reads_is_accepted() => Decide([]).Should().BeEmpty();

    [Fact]
    public void A_change_is_accepted_when_every_dependent_version_compiles()
    {
        var decision = Decide([Version("Heating"), Version("Lights", current: false, draft: true)]);

        decision.Should().BeEmpty();
    }

    [Fact]
    public void A_version_that_neither_reads_nor_writes_the_helper_never_blocks_it()
    {
        var decision = Decide([Version(reads: false, writes: false, diagnostics: ["node-ports-unresolved"], runs: 4, suspensions: 2)]);

        decision.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_current_or_draft_version_that_does_not_compile_blocks_the_change_and_is_named(bool current, bool draft)
    {
        var decision = Decide([Version("Heating", current, draft, diagnostics: ["expression-type-mismatch: Number is not Int"])]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.VersionDoesNotCompile);
        blocker.Subject.Should().Contain("Heating");
        blocker.Detail.Should().Contain("expression-type-mismatch");
    }

    [Fact]
    public void A_version_whose_compile_could_not_be_answered_blocks_the_change()
    {
        var decision = Decide([Version(unanswered: true)]);

        decision.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.VersionDoesNotCompile);
    }

    [Fact]
    public void An_unfinished_run_of_a_dependent_version_blocks_the_change_though_the_version_compiles()
    {
        var decision = Decide([Version("Heating", runs: 3)]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
        blocker.Subject.Should().Contain("Heating");
        blocker.Detail.Should().Contain("3");
    }

    [Fact]
    public void A_parked_suspension_of_a_dependent_version_blocks_the_change_though_the_version_compiles()
    {
        var decision = Decide([Version("Heating", suspensions: 1)]);

        decision.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.ParkedSuspension);
    }

    [Fact]
    public void A_version_only_a_run_still_names_blocks_the_change_by_its_run_and_not_by_its_compile()
    {
        var decision = Decide([Version(current: false, draft: false, diagnostics: ["node-ports-unresolved"], runs: 1)]);

        decision.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.UnfinishedRun);
    }

    [Fact]
    public void A_SetHelperValue_node_that_names_the_helper_blocks_the_change_though_the_version_compiles()
    {
        var decision = Decide([Version("Counter reset", reads: false, writes: true)]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.SetHelperValueNode);
        blocker.Subject.Should().Contain("Counter reset");
    }

    [Fact]
    public void Every_reason_is_listed_once_per_version_so_the_author_sees_all_of_them()
    {
        var decision = Decide([Version("Heating", writes: true, diagnostics: ["rule"], runs: 2, suspensions: 1)]);

        decision.Select(b => b.Code).Should().BeEquivalentTo(
        [
            HelperTypeChangeBlocker.VersionDoesNotCompile,
            HelperTypeChangeBlocker.UnfinishedRun,
            HelperTypeChangeBlocker.ParkedSuspension,
            HelperTypeChangeBlocker.SetHelperValueNode,
        ]);
    }

    [Fact]
    public void Each_blocked_version_is_listed_on_its_own()
    {
        var decision = Decide([Version("Heating", runs: 1), Version("Lights", runs: 1), Version("Ok")]);

        decision.Select(b => b.Subject).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void An_expression_helper_that_reads_it_and_no_longer_types_blocks_the_change()
    {
        var decision = Decide([], [new ReadingHelperFacts("comfort", "expression-result-type-mismatch: the expression is Number"), new ReadingHelperFacts("fine", null)]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.ReadingHelperDoesNotType);
        blocker.Subject.Should().Contain("comfort");
        blocker.Detail.Should().Contain("expression-result-type-mismatch");
    }

    [Fact]
    public void An_IncrementHelper_node_that_names_the_helper_blocks_the_change_though_the_version_compiles()
    {
        var decision = Decide([Version("Counting", reads: false, increments: true)]);

        decision.Should().ContainSingle().Which.Code.Should().Be(HelperTypeChangeBlocker.IncrementHelperNode);
    }

    [Fact]
    public void A_change_that_keeps_the_term_is_not_held_up_by_a_compile_or_a_reading_helper()
    {
        var decision = Decide(
            [Version("Heating", writes: true, increments: true, diagnostics: ["rule"], runs: 2, suspensions: 1), Version("Watching", runs: 1)],
            [new ReadingHelperFacts("comfort", "mismatch"), new ReadingHelperFacts("bare", null, Untyped: true)],
            termChanges: false,
            unreadable: ["run 1"]);

        decision.Select(b => b.Code).Should().BeEquivalentTo(
        [
            HelperTypeChangeBlocker.SetHelperValueNode, HelperTypeChangeBlocker.IncrementHelperNode,
            HelperTypeChangeBlocker.UnfinishedRun, HelperTypeChangeBlocker.UnfinishedRun,
            HelperTypeChangeBlocker.ParkedSuspension, HelperTypeChangeBlocker.UnreadableRunRow,
        ]);
    }

    [Fact]
    public void An_expression_helper_that_reads_it_and_declares_no_result_type_blocks_the_change()
    {
        var decision = Decide([], [new ReadingHelperFacts("untyped", null, Untyped: true)]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.ReadingHelperHasNoResultType);
        blocker.Subject.Should().Contain("untyped");
    }

    [Fact]
    public void A_row_whose_manifest_cannot_be_read_blocks_the_change_by_name()
    {
        var decision = Decide([], unreadable: ["run 7", "suspension 9"]);

        decision.Should().HaveCount(2).And.OnlyContain(b => b.Code == HelperTypeChangeBlocker.UnreadableRunRow);
        decision.Select(b => b.Subject).Should().Equal("run 7", "suspension 9");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_trigger_that_compares_the_value_blocks_the_change_by_automation_whether_or_not_the_term_changes(bool termChanges)
    {
        var trigger = new ComparingTriggerFacts(Guid.NewGuid(), "Vacation watch");

        var decision = Decide([], termChanges: termChanges, triggers: [trigger]);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.StateChangeTrigger);
        blocker.Subject.Should().Contain("Vacation watch").And.Contain(trigger.TriggerId.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_version_that_waits_on_a_comparing_trigger_blocks_the_change_though_it_reads_nothing(bool termChanges)
    {
        var decision = Decide([Version("Waiting", current: false, draft: true, reads: false, waits: true)], termChanges: termChanges);

        var blocker = decision.Should().ContainSingle().Subject;
        blocker.Code.Should().Be(HelperTypeChangeBlocker.WaitForTriggerNode);
        blocker.Subject.Should().Contain("Waiting").And.Contain("draft");
    }
}
