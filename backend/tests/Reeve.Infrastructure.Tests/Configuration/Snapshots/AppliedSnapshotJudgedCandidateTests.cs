using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotJudgedCandidateTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private async Task<(IAppliedSnapshotExecution Execution, AppliedSnapshotCandidate First)> BootAsync()
    {
        harness.Declare("""{ "Name": "a" }""");
        harness.Boot();
        await harness.ValidateAsync();
        return (harness.Provider!.GetRequiredService<IAppliedSnapshotExecution>(), harness.Declaration.Candidate!);
    }

    [Fact]
    public async Task The_candidate_that_is_still_the_declaration_is_judged()
    {
        var (execution, candidate) = await BootAsync();
        harness.Feature.Judge = config => config.Name == "a"
            ? Reeve.Application.Configuration.Snapshots.AppliedSnapshotVerdict.Applicable
            : Reeve.Application.Configuration.Snapshots.AppliedSnapshotVerdict.Pending("wrong", "The judge saw another document.");

        var verdict = await execution.JudgeAsync(candidate, CancellationToken.None);

        verdict.IsApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task A_candidate_that_a_reload_replaced_is_not_judged_on_the_new_declaration()
    {
        var (execution, candidate) = await BootAsync();
        harness.Declare("""{ "Name": "b" }""");
        harness.Poll();
        var judged = new List<string?>();
        harness.Feature.Judge = config =>
        {
            judged.Add(config.Name);
            return Reeve.Application.Configuration.Snapshots.AppliedSnapshotVerdict.Applicable;
        };

        var verdict = await execution.JudgeAsync(candidate, CancellationToken.None);

        verdict.IsApplicable.Should().BeFalse();
        verdict.Code.Should().Be(AppliedSnapshotExecution<AppliedSnapshotTestConfig>.DeclarationChangedCode);
        judged.Should().BeEmpty("the document that was compared is no longer the declaration, so nothing is judged");
        (await execution.JudgeAsync(harness.Declaration.Candidate!, CancellationToken.None)).IsApplicable.Should().BeTrue();
        judged.Should().Equal("b");
    }
}
