using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledTypeVerificationTests
{
    private const string TypeId = "verified-type";
    private const string EchoId = "pool-fixture.echo";
    private const string Sha = "a1b2c3";
    private const string KeptSentence = "This verdict is kept until the type is installed again or the backend restarts; a restart of the pool does not clear it.";

    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly List<PooledTypeRefusal> raised = [];
    private readonly ScriptedPool pool = new();
    private readonly RecordingLog<PooledTypeVerification> log = new();
    private readonly FakeFileLists lists = new();
    private readonly PooledTypeVerification verification;

    public PooledTypeVerificationTests()
    {
        verification = BuildVerification(TimeProvider.System);
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
    }

    private PooledTypeVerification BuildVerification(TimeProvider clock) =>
        BuildVerification(clock, new PoolFileOffers(lists, TestPoolLaunches.Child(), NullLogger<PoolFileOffers>.Instance));

    private PooledTypeVerification BuildVerification(TimeProvider clock, IPoolFileOffers offers, PoolLaunches? launches = null)
    {
        var provider = new ServiceCollection().AddSingleton(audit).BuildServiceProvider();
        var built = new PooledTypeVerification(
            clock, new PoolCalls(() => pool.Replicas, launches ?? TestPoolLaunches.Child()), offers, () => records, provider.GetRequiredService<IServiceScopeFactory>(), log);
        built.Refused += raised.Add;
        return built;
    }

    [Fact]
    public async Task A_replica_that_is_abandoned_is_not_called_and_the_verification_ends_as_a_session_end()
    {
        var replica = pool.Publish();
        pool.Replicas.Abandon(replica.ReplicaId, "the pool was abandoned");

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the verification");

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.VerificationProblem.Should().NotBeNull();
        pool.Requests.Should().BeEmpty();
        raised.Should().BeEmpty("a session end is not a judgement of the build");
    }

    [Fact]
    public async Task A_matching_assembly_is_described_once_per_replica_process()
    {
        var replica = pool.Publish();

        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the first verification");
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the second verification");

        pool.Requests.Should().ContainSingle().Which.Should().Be(new DescribeTypeRequest("/plugins/verified/Verified.dll", TypeId, null));
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Sixteen_concurrent_first_uses_describe_once()
    {
        var replica = pool.Publish();
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);

        var uses = Enumerable.Range(0, 16)
            .Select(_ => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None))
            .ToList();

        pool.Requests.Should().ContainSingle("the sixteen first uses share one describe that is still waiting for its answer");
        uses.Should().OnlyContain(use => !use.IsCompleted);
        answer.SetResult(Described(PooledFactories.MinimalDeclaration));
        await Task.WhenAll(uses).GuardedAsync("the sixteen first uses");
        pool.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_describe_for_a_pool_that_connects_from_outside_carries_the_digest_and_the_entry_within_the_build()
    {
        await verification.EnsureAsync(pool.Publish(poolId: OtherPool), Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification");

        pool.Requests.Should().ContainSingle().Which.Should().Be(new DescribeTypeRequest(FakeFileLists.EntryInBuild, TypeId, FakeFileLists.Digest));
    }

    [Fact]
    public async Task A_describe_for_the_default_pool_carries_the_path_and_no_digest()
    {
        await verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification");

        pool.Requests.Should().ContainSingle().Which.Should().Be(new DescribeTypeRequest("/plugins/verified/Verified.dll", TypeId, null));
        lists.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Files_that_cannot_be_listed_fail_the_describe_without_a_kept_refusal_an_audit_entry_or_a_withdrawn_part()
    {
        lists.Fail(new PluginFilesUnreadableException("The file 'bin/Verified.dll' of the plugin build cannot be read."));
        var replica = pool.Publish(poolId: OtherPool);

        var failure = await Assert.ThrowsAsync<PluginFilesUnreadableException>(() => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the failed listing");

        failure.Message.Should().Contain("bin/Verified.dll");
        pool.Requests.Should().BeEmpty();
        raised.Should().BeEmpty("no part is withdrawn");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        lists.Recover();
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the files can be listed");
        pool.Requests.Should().ContainSingle("nothing was kept from the failed listing");
    }

    [Fact]
    public async Task A_replica_lost_while_the_build_is_listed_ends_the_verification_as_a_session_end_and_keeps_nothing()
    {
        using var lost = new CancellationTokenSource();
        var replica = pool.Publish(OtherPool, lost.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lists.HoldUntil(release.Task);

        var use = Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None));
        await lists.Entered.WaitAsync(TimeSpan.FromSeconds(60));
        await lost.CancelAsync();
        var failure = await use.GuardedAsync("the verification after the loss");

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        pool.Requests.Should().BeEmpty();
        raised.Should().BeEmpty("a session end is not a judgement of the build");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Listing_a_build_spends_none_of_the_describes_budget()
    {
        var clock = new FakeTimeProvider();
        var slow = BuildVerification(clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lists.HoldUntil(release.Task);

        var use = slow.EnsureAsync(pool.Publish(poolId: OtherPool), Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await lists.Entered.WaitAsync(TimeSpan.FromSeconds(60));
        clock.Advance(PooledTypeVerification.DescribeBudget * 2);
        pool.Requests.Should().BeEmpty("the listing has not ended");
        release.SetResult();
        await use.GuardedAsync("the verification after the listing");

        pool.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_pool_that_answers_files_unavailable_is_not_a_verdict_and_nothing_is_withdrawn()
    {
        var replica = pool.Publish(poolId: OtherPool);
        pool.Fail(new PoolCallException(PluginCallCodes.FilesUnavailable, "The pool could not fetch 'bin/Verified.dll'."));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the failed describe");

        failure.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        failure.VerificationProblem.Should().BeNull();
        raised.Should().BeEmpty("no part is withdrawn");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the fetch works");
        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sixteen_concurrent_first_uses_in_a_pool_that_connects_from_outside_describe_once_and_offer_one_digest()
    {
        var replica = pool.Publish(poolId: OtherPool);
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);

        var uses = Enumerable.Range(0, 16)
            .Select(_ => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None))
            .ToList();
        await pool.WaitForRequestAsync();

        uses.Should().OnlyContain(use => !use.IsCompleted);
        answer.SetResult(Described(PooledFactories.MinimalDeclaration));
        await Task.WhenAll(uses).GuardedAsync("the sixteen first uses");
        pool.Requests.Should().ContainSingle().Which.FilesDigest.Should().Be(FakeFileLists.Digest);
        lists.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_new_replica_process_is_verified_again()
    {
        var first = pool.Publish();
        await verification.EnsureAsync(first, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification on the first process");

        var second = pool.Publish();
        await verification.EnsureAsync(second, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification on the second process");

        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_difference_refuses_and_names_the_member_path_and_no_value()
    {
        var expected = WithBlock(Block() with { DisplayName = "Original Display Name" });
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed Display Name" })));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(expected), CancellationToken.None)).GuardedAsync("the refusal");

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        refused.Message.Should().Contain("parts.blocks[0].displayName")
            .And.NotContain("Original Display Name").And.NotContain("Changed Display Name");
    }

    [Fact]
    public async Task A_refused_type_is_not_described_again()
    {
        var replica = pool.Publish();
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));
        var expected = WithBlock(Block());
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(expected), CancellationToken.None)).GuardedAsync("the first refusal");

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(expected), CancellationToken.None)).GuardedAsync("the second refusal");
        var onAnotherProcess = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(pool.Publish(), Source(expected), CancellationToken.None)).GuardedAsync("the refusal on another process");

        again.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        onAnotherProcess.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        pool.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_is_recorded_audited_and_raised_once()
    {
        var replica = pool.Publish();
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));
        var expected = WithBlock(Block());

        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(expected), CancellationToken.None)).GuardedAsync("the first refusal");
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(expected), CancellationToken.None)).GuardedAsync("the second refusal");

        raised.Should().ContainSingle().Which.Should().Match<PooledTypeRefusal>(refusal =>
            refusal.PluginTypeId == TypeId && refusal.Code == PluginCallCodes.DeclarationMismatch && refusal.Version == "1.2.0");
        var occurrence = records.Occurrences.ForType(TypeId).Should().ContainSingle().Subject;
        occurrence.Count.Should().Be(1);
        occurrence.Key.Subject.Should().Be(new FaultSubject.Registration(TypeId));
        occurrence.LatestReason.Should().StartWith($"{PluginCallCodes.DeclarationMismatch}: ");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected" && entry.EntityType == "PluginType"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pool_that_ended_during_the_describe_keeps_no_verdict()
    {
        var replica = pool.Publish();
        pool.Fail(new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));

        var transient = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the transient failure");
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the pool came back");

        transient.Code.Should().Be(PoolCallCodes.SessionEnded);
        pool.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_describe_that_ended_with_the_launched_pool_names_the_pool_and_the_words_not_running()
    {
        pool.Fail(new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the failure");

        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
        failure.Absence.Should().Be(PoolFailures.NotRunningWords);
    }

    [Fact]
    public async Task A_describe_that_ended_with_the_pool_that_connects_names_the_pool_and_the_words_not_connected()
    {
        var launches = TestPoolLaunches.None();
        var connecting = BuildVerification(TimeProvider.System, new PoolFileOffers(lists, launches, NullLogger<PoolFileOffers>.Instance), launches);
        pool.Fail(new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => connecting.EnsureAsync(pool.Publish(PoolIds.Default), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the failure");

        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
        failure.Absence.Should().Be(PoolFailures.NotConnectedWords);
    }

    [Fact]
    public async Task A_describe_that_was_running_when_the_pool_ended_carries_no_version_and_met_a_pool()
    {
        var ended = new CancellationTokenSource();
        var replica = pool.Publish(lost: ended.Token);
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);
        var verifying = verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await pool.WaitForRequestAsync();

        await ended.CancelAsync();
        answer.SetException(new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));
        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => verifying).GuardedAsync("the describe that was running");

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        PooledCallFailures.CarriesNoVersion(failure).Should().BeTrue();
        PooledCallFailures.MetNoPool(failure).Should().BeFalse();
        failure.IsVerificationVerdict.Should().BeFalse();
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_describe_cancelled_by_the_end_of_the_pool_carries_no_version_and_met_a_pool()
    {
        var ended = new CancellationTokenSource();
        var replica = pool.Publish(lost: ended.Token);
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);
        var verifying = verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await pool.WaitForRequestAsync();

        await ended.CancelAsync();
        answer.SetCanceled(ended.Token);
        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => verifying).GuardedAsync("the describe that was running");

        PooledCallFailures.MetNoPool(failure).Should().BeFalse();
        PooledCallFailures.CarriesNoVersion(failure).Should().BeTrue();
    }

    [Fact]
    public async Task A_describe_that_overran_its_budget_is_a_failure_that_met_a_pool_carries_no_version_and_keeps_nothing()
    {
        var replica = pool.Publish();
        pool.Fail(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call did not finish in time."));

        var overran = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the overrun");
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the overrun");

        overran.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        overran.Message.Should().Contain(TypeId).And.Contain($"the pool '{replica.PoolId}' did not describe it within 30 s").And.NotContain("not running");
        PooledCallFailures.MetNoPool(overran).Should().BeFalse();
        PooledCallFailures.CarriesNoVersion(overran).Should().BeTrue();
        overran.IsVerificationVerdict.Should().BeFalse();
        pool.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_describe_that_the_budget_timer_cancelled_is_the_same_overrun_and_keeps_nothing()
    {
        var clock = new FakeTimeProvider();
        var timed = BuildVerification(clock);
        var replica = pool.Publish();
        pool.HoldUntilCancelled();

        var describing = timed.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await pool.WaitForRequestAsync().GuardedAsync("the describe request");
        describing.IsCompleted.Should().BeFalse("the budget has not elapsed");
        clock.Advance(PooledTypeVerification.DescribeBudget);
        var overran = await Assert.ThrowsAsync<PooledPluginCallException>(() => describing).GuardedAsync("the overrun");
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
        await timed.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the overrun");

        overran.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        overran.Message.Should().Contain(TypeId).And.Contain($"the pool '{replica.PoolId}' did not describe it within 30 s").And.NotContain("not running");
        PooledCallFailures.MetNoPool(overran).Should().BeFalse();
        PooledCallFailures.CarriesNoVersion(overran).Should().BeTrue();
        overran.IsVerificationVerdict.Should().BeFalse();
        pool.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_describe_that_overran_its_budget_fails_a_block_with_the_retryable_pool_lost_code_and_the_text_of_the_verification()
    {
        pool.Fail(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call did not finish in time."));

        var overran = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the overrun");

        var failure = PooledBlockFailures.Map(overran, EchoId);
        failure.Should().BeOfType<PooledBlockPoolLostException>().Which.Code.Should().Be(PooledBlockCodes.PoolLost);
        failure.Message.Should().Be(overran.Message);
    }

    [Fact]
    public async Task A_describe_that_overran_its_budget_does_not_depend_on_the_text_the_pool_sent()
    {
        pool.Fail(new PoolCallException(PoolCallCodes.DeadlineExceeded, "secret-from-the-pool"));

        var overran = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the overrun");

        overran.Message.Should().NotContain("secret-from-the-pool");
    }

    [Fact]
    public async Task A_verification_that_found_no_pool_does_not()
    {
        var replica = pool.Publish(lost: new CancellationToken(canceled: true));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the verification without a pool");

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        PooledCallFailures.CarriesNoVersion(failure).Should().BeTrue();
        failure.IsVerificationVerdict.Should().BeFalse();
        pool.Requests.Should().BeEmpty();
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_handler_fault_keeps_no_verdict()
    {
        var replica = pool.Publish();
        pool.Fail(new PoolCallException(PoolCallCodes.HandlerFailed, "The handler failed."));

        var fault = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the handler fault");
        pool.Answer(Described(PooledFactories.MinimalDeclaration));
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the handler fault");

        fault.Code.Should().Be(PoolCallCodes.HandlerFailed);
        pool.Requests.Should().HaveCount(2);
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Forget_lets_the_type_be_verified_again()
    {
        var replica = pool.Publish();
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the first verification");

        verification.Forget(TypeId);
        await verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None).GuardedAsync("the verification after the type was forgotten");

        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Forget_lets_a_refused_type_be_verified_again()
    {
        var replica = pool.Publish();
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the refusal");

        verification.Forget(TypeId);
        pool.Answer(Described(WithBlock(Block())));
        await verification.EnsureAsync(replica, Source(WithBlock(Block())), CancellationToken.None).GuardedAsync("the verification after the reinstall");

        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_later_schema_member_the_backend_does_not_know_is_no_difference()
    {
        var later = PooledFactories.MinimalDeclaration with { SchemaVersion = PluginDeclarationSchema.Current + 1 };

        await verification.EnsureAsync(pool.Publish(), Source(later), CancellationToken.None).GuardedAsync("the verification of a later schema version");

        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_the_assembly_does_not_export_is_refused_with_type_not_found()
    {
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'. Exported types: other."));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal");

        refused.Code.Should().Be(PluginCallCodes.TypeNotFound);
        refused.Message.Should().Contain(PluginCallCodes.TypeNotFound);
        records.Occurrences.ForType(TypeId).Should().ContainSingle().Which.LatestReason.Should().StartWith($"{PluginCallCodes.TypeNotFound}: ");
        raised.Should().ContainSingle().Which.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }

    [Fact]
    public async Task A_refusal_with_a_code_of_the_pool_names_the_pool_once_in_the_failure_and_once_in_the_error_log()
    {
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(poolId: "edge"), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal");

        refused.Message.Should().EndWith($"Refused by the pool 'edge'. {KeptSentence}");
        refused.Message.Split("'edge'").Should().HaveCount(2);
        var line = log.At(LogLevel.Error).Should().ContainSingle().Subject;
        line.Should().Contain(PluginCallCodes.TypeNotFound).And.Contain(TypeId);
        line.Split("'edge'").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_type_that_uses_a_missing_host_type_is_refused_with_its_names()
    {
        var replica = pool.Publish();
        pool.Fail(new PoolCallException(
            PluginCallCodes.HostTypeMissing, "The plugin uses Some.Missing.Type, Other.Missing.Type, which this host does not provide; install a release built for this host."));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal");
        var again = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the second refusal");

        refused.Code.Should().Be(PluginCallCodes.HostTypeMissing);
        refused.Message.Should().Contain("Some.Missing.Type").And.Contain("Other.Missing.Type");
        again.Message.Should().Be(refused.Message);
        pool.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refusal_does_not_hold_for_a_replaced_file()
    {
        var replica = pool.Publish();
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the refusal");

        pool.Answer(Described(WithBlock(Block())));
        await verification.EnsureAsync(replica, Source(WithBlock(Block()), sha: "replaced"), CancellationToken.None).GuardedAsync("the verification of the replaced file");

        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_describe_for_the_others()
    {
        var replica = pool.Publish();
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);
        using var giveUp = new CancellationTokenSource();
        var leaving = verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), giveUp.Token);
        var staying = verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None);

        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving).GuardedAsync("the caller that gave up");
        answer.SetResult(Described(PooledFactories.MinimalDeclaration));
        await staying.GuardedAsync("the caller that stayed");

        pool.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_withdrawal_after_a_reinstall_leaves_the_new_owner()
    {
        using var rig = new PooledPartsRig();
        var first = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([first]);
        await registrar.RegisterBootAsync(CancellationToken.None);
        var held = await rig.Gate.EnterAsync(PooledPartsRig.FixtureTypeId, CancellationToken.None);

        var withdrawing = registrar.WithdrawAsync(PooledPartsRig.FixtureTypeId, first.Version, first.AssemblyPath, "refused");
        var second = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var reinstall = registrar.Prepare(second, second.Version);
        reinstall.Blocks!.Complete([], null, registrar.CommitMakingCurrent(second, RegistryCommits.Immediate)).Should().NotBeNull();
        held.Dispose();
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the withdrawal");

        withdrawing.IsCompletedSuccessfully.Should().BeTrue();
        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>();
        registrar.CurrentOf(PooledPartsRig.FixtureTypeId).Should().BeSameAs(second);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(second.Version));
    }

    [Fact]
    public async Task A_withdrawal_removes_the_parts_of_the_current_owner_with_the_reason()
    {
        using var rig = new PooledPartsRig();
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        await registrar.WithdrawAsync(PooledPartsRig.FixtureTypeId, owner.Version, owner.AssemblyPath, "the plugin does not match its manifest").GuardedAsync("the withdrawal");

        rig.Blocks.Find(EchoId).Should().BeNull();
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.NotSwapped(owner.Version, "the plugin does not match its manifest"));
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the recorded withdrawal");
    }

    [Fact]
    public async Task A_withdrawal_for_a_refusal_records_the_problem_without_the_code()
    {
        using var rig = new PooledPartsRig();
        var owner = rig.Owner(parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([owner]);
        await registrar.RegisterBootAsync(CancellationToken.None);

        registrar.Withdraw(new PooledTypeRefusal(PoolIds.Default, PooledPartsRig.FixtureTypeId, owner.Version, owner.AssemblyPath, PluginCallCodes.DeclarationMismatch, "The plugin does not match its manifest at factory.displayName."));
        await registrar.Withdrawn(PooledPartsRig.FixtureTypeId).GuardedAsync("the withdrawal");

        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.NotSwapped(owner.Version, "The plugin does not match its manifest at factory.displayName."));
    }

    [Fact]
    public async Task A_refusal_reads_the_same_in_the_fault_and_the_block_failure_and_the_occurrence_leaves_the_kept_sentence_out()
    {
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the refusal");

        refused.Message.Should().Be($"{refused.Code}: {refused.VerificationProblem}");
        refused.Message.Should().EndWith(KeptSentence);
        records.Occurrences.ForType(TypeId).Single().LatestReason.Should().Be($"{refused.Code}: {raised.Single().Problem}").And.NotContain(KeptSentence);
        var failure = PooledBlockFailures.Map(refused, EchoId);
        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().Be(refused.Message);
    }

    [Fact]
    public async Task A_refusal_for_a_describe_answer_that_is_too_large_does_not_read_as_outputs_that_do_not_fit()
    {
        pool.Fail(new PoolCallException(PoolCallCodes.ResponseTooLarge, "The answer is larger than one frame."));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal");

        var failure = PooledBlockFailures.Map(refused, EchoId);
        failure.Should().BeOfType<PooledBlockException>();
        failure.Message.Should().Be(refused.Message).And.NotContain("do not fit");
    }

    [Fact]
    public async Task A_pool_that_is_not_running_during_the_verification_is_retryable_with_the_text_of_the_verification()
    {
        pool.Fail(new PoolCallException(PoolCallCodes.SessionEnded, "The session ended."));

        var transient = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the transient failure");

        var failure = PooledBlockFailures.Map(transient, EchoId);
        failure.Should().BeOfType<PooledBlockPoolLostException>().Which.Code.Should().Be(PooledBlockCodes.PoolLost);
        failure.Message.Should().Be(transient.Message).And.NotContain("was lost while the block was executing");
    }

    [Fact]
    public async Task A_describe_the_pool_could_not_fetch_the_files_for_fails_a_block_without_retry_and_with_the_code_first()
    {
        pool.Fail(new PoolCallException(PluginCallCodes.FilesUnavailable, "The files of the plugin could not be fetched from the backend."));

        var unavailable = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the failure");

        var failure = PooledBlockFailures.Map(unavailable, EchoId);
        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().StartWith($"{PluginCallCodes.FilesUnavailable}:").And.Contain("could not be fetched");
        PooledCallFailures.MetNoPool(unavailable).Should().BeFalse();
        records.Occurrences.ForType(TypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_success_for_another_file_leaves_the_kept_refusal_of_the_registered_one()
    {
        var replica = pool.Publish();
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));
        var kept = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the refusal");

        pool.Answer(Described(WithBlock(Block())));
        await verification.EnsureAsync(replica, Source(WithBlock(Block()), sha: "pinned"), CancellationToken.None).GuardedAsync("the verification of the pinned file");
        var again = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the kept refusal");

        again.Message.Should().Be(kept.Message);
        pool.Requests.Should().HaveCount(2, "the kept refusal answers without a pool call");
    }

    [Fact]
    public async Task A_failed_audit_write_is_logged_as_a_warning()
    {
        var logs = new RecordingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var failing = Substitute.For<IAuditWriter>();
        failing.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("the store is down")));
        var provider = new ServiceCollection().AddSingleton(failing).BuildServiceProvider();
        var auditing = new PooledTypeVerification(
            TimeProvider.System, new PoolCalls(() => pool.Replicas, TestPoolLaunches.Child()), InertFileOffers.Instance, () => records, provider.GetRequiredService<IServiceScopeFactory>(), loggers.CreateLogger<PooledTypeVerification>());
        pool.Answer(Described(WithBlock(Block() with { DisplayName = "Changed" })));

        await Assert.ThrowsAsync<PooledPluginCallException>(() => auditing.EnsureAsync(pool.Publish(), Source(WithBlock(Block())), CancellationToken.None)).GuardedAsync("the refusal");

        logs.Entries.Single(entry => entry.Message.Contains("plugin.load.rejected")).Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_refusal_of_the_replaced_owner_leaves_the_new_owner()
    {
        using var rig = new PooledPartsRig();
        var first = rig.Owner(path: "/plugins/first/Fixture.dll", version: "1.0.0", parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        var registrar = rig.Registrar([first]);
        await registrar.RegisterBootAsync(CancellationToken.None);
        var second = rig.Owner(path: "/plugins/second/Fixture.dll", version: "2.0.0", parts: PooledPartsRig.Parts(PooledPartsRig.FixtureBlock(EchoId)));
        registrar.Prepare(second, second.Version).Blocks!.Complete([], null, registrar.CommitMakingCurrent(second, RegistryCommits.Immediate));

        await registrar.WithdrawAsync(PooledPartsRig.FixtureTypeId, first.Version, first.AssemblyPath, "refused for the replaced owner").GuardedAsync("the withdrawal");

        rig.Blocks.Find(EchoId).Should().BeOfType<PooledWorkflowBlockFactory>();
        registrar.CurrentOf(PooledPartsRig.FixtureTypeId).Should().BeSameAs(second);
        rig.Records.Read(PooledPartsRig.FixtureTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(second.Version));
    }

    [Fact]
    public void A_commit_guarded_by_an_owner_writes_nothing_once_another_owner_is_current()
    {
        using var rig = new PooledPartsRig();
        var first = rig.Owner(path: "/plugins/first/Fixture.dll", version: "1.0.0");
        var second = rig.Owner(path: "/plugins/second/Fixture.dll", version: "2.0.0");
        var registrar = rig.Registrar([first]);
        var written = new List<string>();

        registrar.CommitMakingCurrent(second, RegistryCommits.Immediate)(() => written.Add("second becomes current"));
        var stale = registrar.CommitWhileCurrent(first, RegistryCommits.Immediate)(() => written.Add("stale write"));
        var current = registrar.CommitWhileCurrent(second, RegistryCommits.Immediate)(() => written.Add("current write"));

        stale.Should().BeFalse();
        current.Should().BeTrue();
        written.Should().Equal("second becomes current", "current write");
    }

    [Fact]
    public async Task A_refusal_of_one_declaration_does_not_answer_for_another_declaration_of_the_same_file()
    {
        var replica = pool.Publish();
        var installed = WithBlock(Block());
        var updated = WithBlock(Block() with { DisplayName = "Changed" });
        pool.Answer(Described(installed));

        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(updated), CancellationToken.None)).GuardedAsync("the refusal of the update");
        await verification.EnsureAsync(replica, Source(installed), CancellationToken.None).GuardedAsync("the verification of the installed declaration");

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(updated), CancellationToken.None)).GuardedAsync("the kept refusal of the update");
        again.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        pool.Requests.Should().HaveCount(2, "the update was refused once and the installed declaration was described once");
    }

    [Fact]
    public async Task A_match_of_one_declaration_does_not_answer_for_another_declaration_of_the_same_file()
    {
        var replica = pool.Publish();
        var installed = WithBlock(Block());
        var updated = WithBlock(Block() with { DisplayName = "Changed" });
        pool.Answer(Described(installed));

        await verification.EnsureAsync(replica, Source(installed), CancellationToken.None).GuardedAsync("the verification of the installed declaration");
        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(updated), CancellationToken.None)).GuardedAsync("the verification of the update");

        refused.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        pool.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Forgetting_a_type_clears_the_verdicts_of_all_its_declarations()
    {
        var replica = pool.Publish();
        var installed = WithBlock(Block());
        var updated = WithBlock(Block() with { DisplayName = "Changed" });
        pool.Answer(Described(installed));
        await verification.EnsureAsync(replica, Source(installed), CancellationToken.None).GuardedAsync("the verification of the installed declaration");
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(replica, Source(updated), CancellationToken.None)).GuardedAsync("the refusal of the update");
        pool.Requests.Should().HaveCount(2);

        verification.Forget(TypeId);

        pool.Answer(Described(updated));
        await verification.EnsureAsync(replica, Source(updated), CancellationToken.None).GuardedAsync("the verification of the update after the forgetting");
        pool.Answer(Described(installed));
        await verification.EnsureAsync(replica, Source(installed), CancellationToken.None).GuardedAsync("the verification of the installed declaration after the forgetting");
        pool.Requests.Should().HaveCount(4, "both declarations are described again");
    }

    private const string OtherPool = "other";

    private static readonly PluginDeclaration Installed = WithBlock(Block());

    private static readonly PluginDeclaration Changed = WithBlock(Block() with { DisplayName = "Changed" });

    [Fact]
    public async Task A_type_refused_in_one_pool_is_described_again_in_another_pool_and_can_pass_there()
    {
        var refusingPool = pool.Publish();
        pool.Answer(Described(Changed));
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(refusingPool, Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the default pool");
        pool.Answer(Described(Installed));

        await verification.EnsureAsync(pool.Publish(poolId: OtherPool), Source(Installed), CancellationToken.None).GuardedAsync("the verification in the other pool");

        pool.Requests.Should().HaveCount(2, "the other pool is asked once, whatever the first pool answered");
    }

    [Fact]
    public async Task A_refusal_kept_for_one_pool_does_not_answer_an_ensure_for_another_pools_replica()
    {
        pool.Answer(Described(Changed));
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(pool.Publish(), Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the default pool");

        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(pool.Publish(poolId: OtherPool), Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the other pool");

        pool.Requests.Should().HaveCount(2, "each pool is asked for itself");
        raised.Select(refusal => refusal.PoolId).Should().Equal(PoolIds.Default, OtherPool);
    }

    [Fact]
    public async Task A_pass_in_one_pool_does_not_clear_a_refusal_kept_for_another()
    {
        var refusingPool = pool.Publish();
        pool.Answer(Described(Changed));
        var kept = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(refusingPool, Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the default pool");
        pool.Answer(Described(Installed));
        await verification.EnsureAsync(pool.Publish(poolId: OtherPool), Source(Installed), CancellationToken.None).GuardedAsync("the pass in the other pool");

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(refusingPool, Source(Installed), CancellationToken.None)).GuardedAsync("the kept refusal");

        again.Message.Should().Be(kept.Message);
        pool.Requests.Should().HaveCount(2, "the kept refusal of the default pool answers without a pool call");
    }

    [Fact]
    public async Task A_refusal_of_a_pool_that_connects_from_outside_survives_the_loss_of_its_replica_and_says_what_ends_it()
    {
        var lost = new CancellationTokenSource();
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var first = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish("edge", lost.Token), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the first refusal");
        await lost.CancelAsync();

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(poolId: "edge"), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal after the pool restarted");

        pool.Requests.Should().ContainSingle();
        first.Message.Should().EndWith(KeptSentence);
        again.Message.Should().EndWith(KeptSentence);
        again.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }

    [Fact]
    public async Task A_refusal_of_the_default_pool_that_connects_survives_the_loss_of_its_replica_and_says_what_ends_it()
    {
        var launches = TestPoolLaunches.None();
        var connecting = BuildVerification(TimeProvider.System, new PoolFileOffers(lists, launches, NullLogger<PoolFileOffers>.Instance), launches);
        var lost = new CancellationTokenSource();
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var first = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => connecting.EnsureAsync(pool.Publish(PoolIds.Default, lost.Token), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the first refusal");
        await lost.CancelAsync();

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => connecting.EnsureAsync(pool.Publish(poolId: PoolIds.Default), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal after the pool reconnected");

        pool.Requests.Should().ContainSingle();
        first.Message.Should().EndWith(KeptSentence);
        again.Message.Should().EndWith(KeptSentence);
        again.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }

    [Fact]
    public async Task A_refusal_of_the_default_pool_the_backend_launches_survives_the_loss_of_its_replica_and_says_what_ends_it()
    {
        var lost = new CancellationTokenSource();
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var first = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(PoolIds.Default, lost.Token), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the first refusal");
        await lost.CancelAsync();

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(pool.Publish(poolId: PoolIds.Default), Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the refusal after the pool process restarted");

        pool.Requests.Should().ContainSingle();
        first.Message.Should().EndWith(KeptSentence);
        again.Message.Should().EndWith(KeptSentence);
        again.Code.Should().Be(PluginCallCodes.TypeNotFound);
    }

    [Fact]
    public async Task A_refusal_of_the_default_pool_says_what_ends_it()
    {
        var replica = pool.Publish();
        pool.Fail(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var first = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the first refusal");

        var again = await Assert.ThrowsAsync<PooledPluginCallException>(
            () => verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None)).GuardedAsync("the kept refusal");

        first.Message.Should().EndWith($"Refused by the pool '{PoolIds.Default}'. {KeptSentence}");
        again.Message.Should().Be(first.Message);
        again.VerificationProblem.Should().Be($"{raised.Single().Problem} {KeptSentence}");
    }

    [Fact]
    public async Task A_refusal_that_was_not_kept_because_its_replica_was_lost_does_not_claim_to_be_kept()
    {
        var lost = new CancellationTokenSource();
        var replica = pool.Publish("edge", lost.Token);
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);
        var verifying = verification.EnsureAsync(replica, Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await pool.WaitForRequestAsync();

        await lost.CancelAsync();
        answer.SetException(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => verifying).GuardedAsync("the answer of the lost replica");

        refused.Message.Should().EndWith("Refused by the pool 'edge'.");
        refused.Message.Should().NotContain("kept until");
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_replicas_of_a_pool_that_connects_from_outside_each_describe_and_both_refusals_end_with_the_kept_sentence()
    {
        var answer = new TaskCompletionSource<PluginTypeDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.AnswerWhen(answer.Task);
        var first = verification.EnsureAsync(pool.Publish(poolId: "edge"), Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        var second = verification.EnsureAsync(pool.Publish(poolId: "edge"), Source(PooledFactories.MinimalDeclaration), CancellationToken.None);
        await pool.WaitForRequestsAsync(2);

        answer.SetException(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'."));
        var refusedFirst = await Assert.ThrowsAsync<PooledPluginCallException>(() => first).GuardedAsync("the first replica's refusal");
        var refusedSecond = await Assert.ThrowsAsync<PooledPluginCallException>(() => second).GuardedAsync("the second replica's refusal");

        refusedFirst.Message.Should().EndWith(KeptSentence);
        refusedSecond.Message.Should().EndWith(KeptSentence);
        raised.Should().ContainSingle("the refusal is reported once, by the replica whose describe was kept");
    }

    [Fact]
    public async Task A_refusal_names_the_pool_in_what_it_raises_and_records()
    {
        var logs = new RecordingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var written = new List<AuditEntry>();
        var recording = Substitute.For<IAuditWriter>();
        recording.WriteAsync(Arg.Do<AuditEntry>(written.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var provider = new ServiceCollection().AddSingleton(recording).BuildServiceProvider();
        var naming = new PooledTypeVerification(
            TimeProvider.System, new PoolCalls(() => pool.Replicas, TestPoolLaunches.Child()), InertFileOffers.Instance, () => records, provider.GetRequiredService<IServiceScopeFactory>(), loggers.CreateLogger<PooledTypeVerification>());
        var refusals = new List<PooledTypeRefusal>();
        naming.Refused += refusals.Add;
        pool.Answer(Described(Changed));

        var refused = await Assert.ThrowsAsync<PooledPluginCallException>(() => naming.EnsureAsync(pool.Publish(poolId: OtherPool), Source(Installed), CancellationToken.None)).GuardedAsync("the refusal");

        refusals.Should().ContainSingle().Which.PoolId.Should().Be(OtherPool);
        refused.VerificationProblem.Should().Contain($"'{OtherPool}'");
        records.Occurrences.ForType(TypeId).Single().LatestReason.Should().Contain($"'{OtherPool}'");
        var entry = written.Should().ContainSingle(item => item.Action == "plugin.load.rejected").Subject;
        JsonSerializer.SerializeToElement(entry.Metadata).GetProperty("poolId").GetString().Should().Be(OtherPool);
        logs.Entries.Should().ContainSingle(item => item.Level == LogLevel.Error).Which.Message.Should().Contain($"'{OtherPool}'");
    }

    [Fact]
    public async Task Forget_clears_the_refusals_kept_in_both_pools()
    {
        var first = pool.Publish();
        var second = pool.Publish(poolId: OtherPool);
        pool.Answer(Described(Changed));
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(first, Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the default pool");
        await Assert.ThrowsAsync<PooledPluginCallException>(() => verification.EnsureAsync(second, Source(Installed), CancellationToken.None)).GuardedAsync("the refusal in the other pool");

        verification.Forget(TypeId);

        pool.Answer(Described(Installed));
        await verification.EnsureAsync(first, Source(Installed), CancellationToken.None).GuardedAsync("the verification in the default pool after the forgetting");
        await verification.EnsureAsync(second, Source(Installed), CancellationToken.None).GuardedAsync("the verification in the other pool after the forgetting");
        pool.Requests.Should().HaveCount(4);
    }

    private static PluginTypeDescriptor Described(PluginDeclaration declaration) =>
        new(TypeId, declaration.Factory, declaration.Parts);

    private static BlockTypeDescriptor Block() => PooledPartsRig.FixtureBlock(EchoId);

    private static PluginDeclaration WithBlock(BlockTypeDescriptor block) =>
        PooledFactories.MinimalDeclaration with { Parts = PooledPartsRig.Parts(block) };

    private static PooledTypeSource Source(PluginDeclaration declared, string sha = Sha) =>
        new(TypeId, "1.2.0", "/plugins/verified/Verified.dll", sha, declared);

    private sealed class ScriptedPool : IPoolCaller
    {
        private readonly Lock gate = new();
        private readonly List<DescribeTypeRequest> requests = [];
        private readonly SemaphoreSlim arrived = new(0);
        private readonly TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource heldCall = new();
        private Func<Task<PluginTypeDescriptor>> next = () => throw new InvalidOperationException("The scripted pool has no answer.");

        public IReadOnlyList<DescribeTypeRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public PublishedReplicasOf Replicas { get; } = new();

        public PoolReplica Publish(string poolId = PoolIds.Default, CancellationToken lost = default) =>
            Replicas.Add(new(poolId, PoolReplicaId.New(), Environment.ProcessId, this, lost));

        public Task WaitForRequestAsync() => requested.Task.WaitAsync(TimeSpan.FromSeconds(60));

        public async Task WaitForRequestsAsync(int count)
        {
            for (var seen = 0; seen < count; seen++)
            {
                Assert.True(
                    await arrived.WaitAsync(TimeSpan.FromSeconds(60)),
                    $"Request {seen + 1} of {count} did not arrive within 60 s.");
            }
        }

        public void Answer(PluginTypeDescriptor descriptor) => next = () => Task.FromResult(descriptor);

        public void AnswerWhen(Task<PluginTypeDescriptor> answer) => next = () => answer;

        public void HoldUntilCancelled() =>
            next = async () =>
            {
                await Task.Delay(Timeout.Infinite, heldCall.Token).ConfigureAwait(false);
                throw new InvalidOperationException("The held call was not cancelled.");
            };

        public void Fail(PoolCallException exception) => next = () => Task.FromException<PluginTypeDescriptor>(exception);

        public async Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            target.Should().Be(LifecycleTargets.Describe);
            options.Class.Should().Be(PoolCallClass.Urgent);
            lock (gate)
            {
                requests.Add((DescribeTypeRequest)(object)request!);
            }

            requested.TrySetResult();
            arrived.Release();

            heldCall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            return (TResponse)(object)await next().ConfigureAwait(false);
        }
    }
}
