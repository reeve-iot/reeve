using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotBoundedResolutionTests : IDisposable
{
    private const string Hanging = "vault:kv/app#hanging";

    private readonly AppliedSnapshotHarness harness = new() { Budget = TimeSpan.FromSeconds(7) };

    public void Dispose() => harness.Dispose();

    private async Task<AppliedSnapshotCandidate> BootHangingAsync()
    {
        harness.Resolver.Hanging.Add(Hanging);
        harness.Declare($$"""{ "Name": "a", "Token_REF": "{{Hanging}}", "Endpoints": [ { "Url": "https://a.example", "Password_REF": "{{Hanging}}" } ] }""");
        harness.Boot();
        await harness.ValidateAsync();
        return harness.Declaration.Candidate!;
    }

    [Fact]
    public async Task A_reference_that_does_not_answer_in_time_is_unresolved_and_the_load_does_not_fail()
    {
        var candidate = await BootHangingAsync();
        var loader = harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>();

        var load = loader.LoadAsync(1, candidate.Sha, candidate.Document, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        harness.Time.Advance(harness.Budget);
        var installed = await load;

        installed.Record.Should().BeNull();
        installed.Unresolved.Select(item => item.Field).Should().BeEquivalentTo(["Token", "Endpoints:0:Password"]);
    }

    [Fact]
    public async Task The_references_are_resolved_together_under_one_deadline()
    {
        var candidate = await BootHangingAsync();
        var loader = harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>();

        var load = loader.LoadAsync(1, candidate.Sha, candidate.Document, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();

        harness.Resolver.InFlight.Should().Be(2, "no reference waits for another");
        harness.Time.Advance(harness.Budget);
        (await load).Unresolved.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_declaration_check_is_bounded_by_the_budget_of_the_checker()
    {
        await BootHangingAsync();

        var check = harness.StatusAsync();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        harness.Time.Advance(harness.Schedule.Budget);
        var status = await check;

        status!.UnresolvedReferences.Select(item => item.Field).Should().BeEquivalentTo(["Token", "Endpoints:0:Password"]);
    }

    [Fact]
    public async Task The_judge_resolves_under_the_budget_of_the_pass_and_not_the_one_of_the_reconcile()
    {
        var candidate = await BootHangingAsync();
        var execution = harness.Provider!.GetRequiredService<IAppliedSnapshotExecution>();

        var judge = execution.JudgeAsync(candidate, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        harness.Time.Advance(harness.Budget);
        harness.Resolver.HangingTokens.Should().NotBeEmpty().And.OnlyContain(token => !token.IsCancellationRequested, "the budget of the reconcile does not bound the pass");
        harness.Time.Advance(AppliedSnapshotExecutor.Interval);
        var verdict = await judge;

        verdict.IsApplicable.Should().BeFalse();
        verdict.Code.Should().Be(AppliedSnapshotExecution<AppliedSnapshotTestConfig>.UnresolvedCode);
    }

    [Fact]
    public async Task The_effects_resolve_under_the_budget_of_the_pass_and_not_the_one_of_the_reconcile()
    {
        var candidate = await BootHangingAsync();
        var execution = harness.Provider!.GetRequiredService<IAppliedSnapshotExecution>();
        var activated = new AppliedSnapshotVersionRecord(AppliedSnapshotTestFeature.Key, 1, candidate.Sha, candidate.Document, harness.Time.GetUtcNow(), null);

        var effects = execution.RunEffectsAsync(activated, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        harness.Time.Advance(harness.Budget);
        harness.Resolver.HangingTokens.Should().NotBeEmpty().And.OnlyContain(token => !token.IsCancellationRequested, "the budget of the reconcile does not bound the pass");
        harness.Time.Advance(AppliedSnapshotExecutor.Interval);

        var failed = async () => await effects;
        (await failed.Should().ThrowAsync<AppliedSnapshotEffectsException>()).Which.Message.Should().Contain("Token");
    }

    [Fact]
    public async Task A_caller_that_cancels_is_still_cancelled()
    {
        var candidate = await BootHangingAsync();
        var loader = harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var load = () => loader.LoadAsync(1, candidate.Sha, candidate.Document, cancelled.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }
}
