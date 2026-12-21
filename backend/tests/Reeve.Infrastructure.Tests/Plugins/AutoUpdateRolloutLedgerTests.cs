using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateRolloutLedgerTests
{
    private const string Type = "matter";
    private const string Installed = "6.1.0";
    private const string Candidate = "6.2.0";
    private const int Max = 3;
    private static readonly DateTimeOffset Now = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Started = Now.AddMinutes(-5);

    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly List<AuditEntry> audited = [];
    private readonly CapturingLogger logger = new();
    private readonly PluginAutoUpdateSubscription sub =
        new(Guid.NewGuid(), Type, Guid.NewGuid(), Installed, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);

    private AutoUpdateRolloutLedger Ledger()
    {
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Do<AuditEntry>(audited.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return new AutoUpdateRolloutLedger(updates, audit, logger, new FixedClock(), Max);
    }

    private static InstallPluginFromRepositoryResponse Response(Guid? intentId)
        => new(Type, Candidate, "/p", RequiresRestart: false, WorkloadUpdateIntentId: intentId);

    private void Outcome(PluginUpdateOutcomeState state, string? detail = null, string version = Candidate)
        => updates.RolloutOutcomeAsync(Type, version, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, Installed, version, detail));

    private Task StageAsync(AutoUpdateRolloutLedger ledger)
        => ledger.RecordInstallReturnedAsync(sub, Candidate, Installed, Started, Response(Guid.NewGuid()), CancellationToken.None);

    private async Task<bool> StageAndSettleAsync(AutoUpdateRolloutLedger ledger, PluginUpdateOutcomeState state, string? detail = null)
    {
        await StageAsync(ledger);
        Outcome(state, detail);
        return await ledger.SettleAsync(sub, Installed, CancellationToken.None);
    }

    [Fact]
    public async Task A_staged_rollout_applies_nothing_and_audits_nothing_yet()
    {
        await StageAsync(Ledger());

        sub.BaselineVersion.Should().Be(Installed);
        sub.LastAppliedVersion.Should().BeNull();
        sub.AutoUpdateAttemptStartedUtc.Should().Be(Started);
        sub.AutoUpdateAttempts.Should().Be(1);
        audited.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rollout_that_is_still_running_is_waited_for_without_a_word()
    {
        var ledger = Ledger();

        var proceed = await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.InProgress);

        proceed.Should().BeFalse();
        sub.AutoUpdateAttemptStartedUtc.Should().NotBeNull();
        audited.Should().BeEmpty();
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rollout_that_committed_is_audited_as_applied_from_the_version_it_replaced()
    {
        var ledger = Ledger();
        sub.FollowInstall(Candidate, Candidate);

        var proceed = await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.Completed);

        proceed.Should().BeTrue();
        sub.BaselineVersion.Should().Be(Candidate);
        sub.AutoUpdateAttempts.Should().Be(0);
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        var applied = audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.applied").Subject;
        AuditMetadataReader.Field(applied, "success").Should().Be("True");
        AuditMetadataReader.Field(applied, "oldVersion").Should().Be(Installed);
        AuditMetadataReader.Field(applied, "newVersion").Should().Be(Candidate);
    }

    [Fact]
    public async Task A_rollout_that_rolled_back_leaves_the_versions_alone_and_audits_the_failure_with_its_reason()
    {
        var ledger = Ledger();

        var proceed = await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RolledBack, "SpecHashMismatch");

        proceed.Should().BeFalse("the retry waits for a later pass");
        sub.BaselineVersion.Should().Be(Installed);
        sub.LastAppliedVersion.Should().BeNull();
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        sub.PendingApprovalVersion.Should().BeNull("one rollback is not yet a pattern");
        var failed = audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.applied").Subject;
        AuditMetadataReader.Field(failed, "success").Should().Be("False");
        AuditMetadataReader.Field(failed, "reason").Should().Be("update_rolled_back");
        AuditMetadataReader.Field(failed, "detail").Should().Contain("SpecHashMismatch");
        AuditMetadataReader.Field(failed, "attemptedVersion").Should().Be(Candidate);
    }

    [Fact]
    public async Task A_rolled_back_candidate_is_admitted_again_until_the_attempts_are_spent()
    {
        var ledger = Ledger();

        for (var attempt = 1; attempt < Max; attempt++)
        {
            (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeTrue($"attempt {attempt} is within the budget");
            await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RolledBack);
        }

        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeTrue("the last attempt is still ahead");
        sub.PendingApprovalVersion.Should().BeNull();
    }

    [Fact]
    public async Task Spending_the_last_attempt_parks_the_candidate_for_the_operator_and_says_so_once()
    {
        var ledger = Ledger();
        for (var attempt = 1; attempt < Max; attempt++)
        {
            await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RolledBack);
        }

        await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RolledBack, "SpecHashMismatch");

        sub.PendingApprovalVersion.Should().Be(Candidate);
        sub.PendingApprovalAnomaliesJson.Should().Contain("update_rolled_back");
        sub.BaselineVersion.Should().Be(Installed);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(Candidate);
        audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.blocked");

        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse("it waits for the operator");
        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse();
        logger.Warnings.Should().ContainSingle("a parked candidate is not announced again on every pass");
    }

    [Fact]
    public async Task A_rollback_that_itself_failed_parks_the_candidate_at_once()
    {
        var ledger = Ledger();

        await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RollbackFailed, "could not restore");

        sub.PendingApprovalVersion.Should().Be(Candidate);
        sub.PendingApprovalAnomaliesJson.Should().Contain("update_rollback_failed");
        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse();
        var failed = audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.applied").Subject;
        AuditMetadataReader.Reason(failed).Should().Be("update_rollback_failed");
    }

    [Fact]
    public async Task A_newer_candidate_gets_a_fresh_budget_and_retires_the_park_of_the_older_one()
    {
        var ledger = Ledger();
        await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RollbackFailed);
        audited.Clear();

        var admitted = await ledger.AdmitCandidateAsync(sub, "6.3.0", CancellationToken.None);

        admitted.Should().BeTrue();
        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.park_superseded");
    }

    [Fact]
    public async Task A_rollout_whose_intent_is_gone_is_retried_without_counting_it_as_a_failure()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        updates.RolloutOutcomeAsync(Type, Candidate, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns((PluginUpdateOutcome?)null);

        var proceed = await ledger.SettleAsync(sub, Installed, CancellationToken.None);

        proceed.Should().BeTrue();
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        sub.PendingApprovalVersion.Should().BeNull();
        audited.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task A_spent_candidate_without_a_park_is_parked_again_and_announced_once()
    {
        var ledger = Ledger();
        await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RollbackFailed);
        sub.ClearPendingApproval();
        audited.Clear();

        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse();
        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse();

        sub.PendingApprovalVersion.Should().Be(Candidate);
        audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.blocked");
    }

    [Fact]
    public async Task A_last_attempt_whose_intent_is_gone_leaves_the_candidate_parked_not_silently_skipped()
    {
        var ledger = Ledger();
        for (var attempt = 1; attempt < Max; attempt++)
        {
            await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RolledBack);
        }

        await StageAsync(ledger);
        updates.RolloutOutcomeAsync(Type, Candidate, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns((PluginUpdateOutcome?)null);
        (await ledger.SettleAsync(sub, Installed, CancellationToken.None)).Should().BeTrue();

        (await ledger.AdmitCandidateAsync(sub, Candidate, CancellationToken.None)).Should().BeFalse();
        sub.PendingApprovalVersion.Should().Be(Candidate);
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.RolledBack)]
    [InlineData(PluginUpdateOutcomeState.RollbackFailed)]
    public async Task A_failure_for_a_version_the_baseline_has_reached_is_audited_but_not_parked(PluginUpdateOutcomeState state)
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(state);

        var proceed = await ledger.SettleAsync(sub, Candidate, CancellationToken.None);

        proceed.Should().BeFalse();
        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.applied");
        audited.Should().NotContain(e => e.Action == "plugin.autoupdate.blocked");
    }

    [Fact]
    public async Task A_rollout_that_stopped_progressing_is_reported_as_stalled_on_every_pass()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);
        updates.ForTypeAsync(Type, Arg.Any<CancellationToken>()).Returns(
            new ActivePluginUpdate(Guid.NewGuid(), Candidate, Now - TimeSpan.FromHours(3)));
        updates.PhaseBudgetAsync(Arg.Any<CancellationToken>()).Returns(TimeSpan.FromMinutes(10));

        (await ledger.SettleAsync(sub, Installed, CancellationToken.None)).Should().BeFalse();
        (await ledger.SettleAsync(sub, Installed, CancellationToken.None)).Should().BeFalse();

        audited.Where(e => AuditMetadataReader.Reason(e) == "update_stalled").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_backend_cluster_that_cannot_be_read_skips_the_stall_check_and_leaves_the_rollout_open()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);
        updates.ForTypeAsync(Type, Arg.Any<CancellationToken>()).Returns(
            new ActivePluginUpdate(Guid.NewGuid(), Candidate, Now - TimeSpan.FromHours(3)));
        updates.PhaseBudgetAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new Reeve.Application.Workflows.WorkflowHostStartingException("starting"));

        (await ledger.SettleAsync(sub, Installed, CancellationToken.None)).Should().BeFalse();

        audited.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("skips its stall check");
    }

    [Fact]
    public async Task A_fault_that_is_not_an_unreadable_backend_cluster_is_not_swallowed_by_the_stall_check()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);
        updates.ForTypeAsync(Type, Arg.Any<CancellationToken>()).Returns(
            new ActivePluginUpdate(Guid.NewGuid(), Candidate, Now - TimeSpan.FromHours(3)));
        updates.PhaseBudgetAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("unexpected"));

        var settle = () => ledger.SettleAsync(sub, Installed, CancellationToken.None);

        await settle.Should().ThrowAsync<InvalidOperationException>();
        audited.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rollout_that_is_progressing_is_not_reported_as_stalled()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);
        updates.ForTypeAsync(Type, Arg.Any<CancellationToken>()).Returns(
            new ActivePluginUpdate(Guid.NewGuid(), Candidate, Now - TimeSpan.FromMinutes(1)));
        updates.PhaseBudgetAsync(Arg.Any<CancellationToken>()).Returns(TimeSpan.FromMinutes(10));

        await ledger.SettleAsync(sub, Installed, CancellationToken.None);

        audited.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rollout_started_before_a_fault_is_adopted_so_it_is_counted_and_settled()
    {
        Outcome(PluginUpdateOutcomeState.InProgress);

        await Ledger().AdoptStartedRolloutAsync(sub, Candidate, Started, CancellationToken.None);

        sub.AutoUpdateAttemptStartedUtc.Should().Be(Started);
        sub.AutoUpdateAttempts.Should().Be(1);
        await updates.Received().RolloutOutcomeAsync(Type, Candidate, Started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_fault_that_started_no_rollout_adopts_nothing()
    {
        updates.RolloutOutcomeAsync(Type, Candidate, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns((PluginUpdateOutcome?)null);

        await Ledger().AdoptStartedRolloutAsync(sub, Candidate, Started, CancellationToken.None);

        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
    }

    [Fact]
    public async Task A_timeout_while_looking_for_a_started_rollout_is_a_warning_not_a_stop()
    {
        updates.RolloutOutcomeAsync(Type, Candidate, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<PluginUpdateOutcome?>(_ => throw new TaskCanceledException("the lookup timed out"));

        await Ledger().AdoptStartedRolloutAsync(sub, Candidate, Started, CancellationToken.None);

        logger.Warnings.Should().ContainSingle("the pass's own token is not cancelled, so the timeout is a failed lookup");
        sub.AutoUpdateAttempts.Should().Be(0);
    }

    [Fact]
    public async Task A_stop_while_looking_for_a_started_rollout_reaches_the_caller()
    {
        using var stopping = new CancellationTokenSource();
        updates.RolloutOutcomeAsync(Type, Candidate, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<PluginUpdateOutcome?>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var act = () => Ledger().AdoptStartedRolloutAsync(sub, Candidate, Started, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Adopting_a_rollout_the_attempt_already_counts_does_not_count_it_twice()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);

        await ledger.AdoptStartedRolloutAsync(sub, Candidate, Started, CancellationToken.None);

        sub.AutoUpdateAttempts.Should().Be(1);
    }

    [Fact]
    public async Task An_abandon_the_sweep_finds_declines_the_version_instead_of_retrying_it()
    {
        var ledger = Ledger();

        var proceed = await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.Abandoned);

        proceed.Should().BeFalse();
        sub.BaselineVersion.Should().Be(Candidate);
        sub.LastAppliedVersion.Should().BeNull("nothing was installed");
        sub.AutoUpdateAttempts.Should().Be(0);
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        sub.PendingApprovalVersion.Should().BeNull();
        audited.Should().ContainSingle(e => e.Action == "plugin.autoupdate.abandoned" && AuditMetadataReader.Field(e, "abandonedVersion") == Candidate);
        audited.Should().NotContain(e => e.Action == "plugin.autoupdate.applied");
        (await ledger.AdmitCandidateAsync(sub, "6.3.0", CancellationToken.None)).Should().BeTrue("a newer version is still offered");
    }

    [Fact]
    public async Task An_abandon_of_a_version_the_baseline_has_reached_ends_the_attempt_without_a_word()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.Abandoned);

        await ledger.SettleAsync(sub, Candidate, CancellationToken.None);

        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        audited.Should().BeEmpty();
    }

    [Fact]
    public async Task The_rollout_is_read_since_the_attempt_began_so_an_earlier_attempts_intents_do_not_count()
    {
        var ledger = Ledger();
        await StageAsync(ledger);
        Outcome(PluginUpdateOutcomeState.InProgress);

        await ledger.SettleAsync(sub, Installed, CancellationToken.None);

        await updates.Received(1).RolloutOutcomeAsync(Type, Candidate, Started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_install_that_committed_at_once_applies_the_version_and_audits_the_version_it_replaced()
    {
        await Ledger().RecordInstallReturnedAsync(sub, Candidate, Installed, Started, Response(null), CancellationToken.None);

        sub.BaselineVersion.Should().Be(Candidate);
        sub.LastAppliedVersion.Should().Be(Candidate);
        var applied = audited.Should().ContainSingle().Subject;
        AuditMetadataReader.Field(applied, "success").Should().Be("True");
        AuditMetadataReader.Field(applied, "oldVersion").Should().Be(Installed);
        AuditMetadataReader.Field(applied, "newVersion").Should().Be(Candidate);
    }

    [Fact]
    public async Task An_install_that_the_permit_parked_applies_nothing()
    {
        sub.SetPendingApproval(Candidate, "[]", Now);

        await Ledger().RecordInstallReturnedAsync(sub, Candidate, Installed, Started, Response(null), CancellationToken.None);

        sub.BaselineVersion.Should().Be(Installed);
        sub.LastAppliedVersion.Should().BeNull();
        audited.Should().BeEmpty();
    }

    [Fact]
    public async Task A_manual_install_of_the_candidate_while_attempts_are_spent_ends_the_hold()
    {
        var ledger = Ledger();
        await StageAndSettleAsync(ledger, PluginUpdateOutcomeState.RollbackFailed);

        sub.FollowInstall(Candidate, Candidate);

        sub.AutoUpdateAttempts.Should().Be(0);
        sub.BaselineVersion.Should().Be(Candidate);
    }

    private sealed class FixedClock : ISystemClock { public DateTimeOffset UtcNow => Now; }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
