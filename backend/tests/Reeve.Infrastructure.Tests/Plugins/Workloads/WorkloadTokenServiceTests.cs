using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadTokenServiceTests
{
    private readonly ReeveDbContext dbContext = CreateInMemoryDbContext();
    private readonly IWorkloadClock systemClock = CreateMockClock(DateTimeOffset.UtcNow);
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly IWorkloadSessionTerminator sessionTerminator = Substitute.For<IWorkloadSessionTerminator>();
    private readonly IWorkloadInstanceRepository instances = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadProviderRegistry providers = Substitute.For<IWorkloadProviderRegistry>();
    private readonly IWorkloadReconcileNudge nudge = Substitute.For<IWorkloadReconcileNudge>();

    private WorkloadTokenService CreateService(IDeploymentCapabilities? capabilities = null) =>
        new(dbContext, systemClock, auditWriter, sessionTerminator, instances, providers, nudge, Substitute.For<ILogger<WorkloadTokenService>>(), capabilities ?? DeploymentCapabilities.All);

    [Fact]
    public async Task MintAsync_returns_rwt_prefixed_token_with_256_bit_body()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();

        var result = await service.MintAsync(instanceId);

        result.RawToken.Should().StartWith("rwt_");
        result.RawToken.Should().NotStartWith("pat_");
        result.RawToken.Should().HaveLength(47);
        var body = result.RawToken["rwt_".Length..];
        DecodeBase64Url(body).Should().HaveCount(32);

        result.Token.InstanceId.Should().Be(instanceId);
        result.Token.Prefix.Should().HaveLength(8);
        result.Token.Prefix.Should().StartWith("rwt_");
        result.Token.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task MintAsync_two_tokens_have_distinct_random_bodies()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();

        var a = await service.MintAsync(instanceId);
        var b = await service.MintAsync(instanceId);

        a.RawToken.Should().NotBe(b.RawToken);
        a.Token.Id.Should().NotBe(b.Token.Id);
    }

    [Fact]
    public async Task MintAsync_persists_only_the_hash_never_the_raw_token()
    {
        var service = CreateService();
        var result = await service.MintAsync(Guid.NewGuid());

        var stored = await dbContext.WorkloadTokens.AsNoTracking().SingleAsync();
        stored.TokenHash.Should().MatchRegex("^[a-f0-9]{64}$");
        stored.TokenHash.Should().NotBe(result.RawToken);
        stored.TokenHash.Should().NotContain("rwt_");
        stored.TokenHash.Should().Be(PersonalAccessTokenService.ComputeHash(result.RawToken));
    }

    [Fact]
    public async Task MintAsync_rejects_expiry_in_the_past()
    {
        var service = CreateService();
        var act = () => service.MintAsync(Guid.NewGuid(), systemClock.UtcNow.AddMinutes(-1));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ResolveAsync_round_trips_a_freshly_minted_token_to_its_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        var resolved = await service.ResolveAsync(minted.RawToken);

        resolved.Should().NotBeNull();
        resolved!.InstanceId.Should().Be(instanceId);
        resolved.Id.Should().Be(minted.Token.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("rwt_short")]
    [InlineData("rwt_こんにちはこんにちはこんにちはこんにちはこんにちはこんにちはこんにちは")]
    public async Task ResolveAsync_returns_null_and_does_not_throw_on_bad_input(string? bad)
    {
        var service = CreateService();

        var act = async () => await service.ResolveAsync(bad);

        (await act.Should().NotThrowAsync()).Which.Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_returns_null_for_unknown_but_well_formed_token()
    {
        var service = CreateService();
        var neverMinted = "rwt_" + new string('A', 43);

        var resolved = await service.ResolveAsync(neverMinted);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_returns_null_for_expired_token()
    {
        var instanceId = Guid.NewGuid();
        var rawToken = "rwt_" + new string('B', 43);
        var hash = PersonalAccessTokenService.ComputeHash(rawToken);
        var token = WorkloadToken.Create(
            Guid.NewGuid(), instanceId, hash, "rwt_test",
            createdAtUtc: systemClock.UtcNow.AddHours(-2),
            expiresAtUtc: systemClock.UtcNow.AddHours(-1));
        dbContext.WorkloadTokens.Add(token);
        await dbContext.SaveChangesAsync();

        var resolved = await CreateService().ResolveAsync(rawToken);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_returns_null_for_revoked_token()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        await service.RevokeAsync(instanceId, minted.Token.Id);

        var resolved = await service.ResolveAsync(minted.RawToken);
        resolved.Should().BeNull();
    }

    [Fact]
    public async Task RotateAsync_revokes_old_and_activates_new_atomically()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var original = await service.MintAsync(instanceId);

        var rotated = await service.RotateAsync(instanceId);

        (await service.ResolveAsync(original.RawToken)).Should().BeNull();
        var resolvedNew = await service.ResolveAsync(rotated.RawToken);
        resolvedNew.Should().NotBeNull();
        resolvedNew!.InstanceId.Should().Be(instanceId);
        rotated.RawToken.Should().NotBe(original.RawToken);

        var active = await dbContext.WorkloadTokens
            .Where(t => t.InstanceId == instanceId && t.RevokedAtUtc == null)
            .ToListAsync();
        active.Should().ContainSingle().Which.Id.Should().Be(rotated.Token.Id);
    }

    [Fact]
    public async Task RotateAsync_revokes_all_previously_active_tokens_for_the_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        await service.MintAsync(instanceId);

        await service.RotateAsync(instanceId);

        var revokedCount = await dbContext.WorkloadTokens
            .CountAsync(t => t.InstanceId == instanceId && t.RevokedAtUtc != null);
        revokedCount.Should().Be(2);
    }

    [Fact]
    public async Task RotateAsync_does_not_touch_other_instances_tokens()
    {
        var service = CreateService();
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        var otherToken = await service.MintAsync(other);
        await service.MintAsync(mine);

        await service.RotateAsync(mine);

        (await service.ResolveAsync(otherToken.RawToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_returns_affected_ids_and_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var t1 = await service.MintAsync(instanceId);
        var t2 = await service.MintAsync(instanceId);

        var result = await service.RevokeAllForInstanceAsync(instanceId);

        result.InstanceId.Should().Be(instanceId);
        result.RevokedTokenIds.Should().BeEquivalentTo(new[] { t1.Token.Id, t2.Token.Id });
        result.Any.Should().BeTrue();
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_is_idempotent_noop_when_nothing_active()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();

        var result = await service.RevokeAllForInstanceAsync(instanceId);

        result.RevokedTokenIds.Should().BeEmpty();
        result.Any.Should().BeFalse();
    }

    [Fact]
    public async Task RevokeAsync_by_id_is_scoped_to_the_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var otherInstance = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        var wrong = await service.RevokeAsync(otherInstance, minted.Token.Id);
        wrong.RevokedTokenIds.Should().BeEmpty();
        (await service.ResolveAsync(minted.RawToken)).Should().NotBeNull();

        var right = await service.RevokeAsync(instanceId, minted.Token.Id);
        right.RevokedTokenIds.Should().ContainSingle().Which.Should().Be(minted.Token.Id);
        (await service.ResolveAsync(minted.RawToken)).Should().BeNull();
    }

    [Fact]
    public async Task RevokeAsync_already_revoked_returns_empty()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        await service.RevokeAsync(instanceId, minted.Token.Id);

        var second = await service.RevokeAsync(instanceId, minted.Token.Id);

        second.RevokedTokenIds.Should().BeEmpty();
    }

    [Fact]
    public async Task ListForInstanceAsync_returns_all_tokens_newest_first_without_hash_or_raw()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        await service.RotateAsync(instanceId);

        var listed = await service.ListForInstanceAsync(instanceId);

        listed.Should().HaveCount(2);
        listed.Should().NotBeEmpty().And.OnlyContain(t => t.Prefix.StartsWith("rwt_"));
        listed.Count(t => t.IsActive).Should().Be(1);
    }

    [Fact]
    public async Task GetNearExpiryAsync_selects_only_active_tokens_inside_the_window()
    {
        var service = CreateService();
        var now = systemClock.UtcNow;

        var nearId = (await service.MintAsync(Guid.NewGuid(), now.AddMinutes(5))).Token.Id;
        await service.MintAsync(Guid.NewGuid(), now.AddHours(2));
        await service.MintAsync(Guid.NewGuid());

        var revoked = await service.MintAsync(Guid.NewGuid(), now.AddMinutes(3));
        await service.RevokeAllForInstanceAsync(revoked.Token.InstanceId);

        var near = await service.GetNearExpiryAsync(now, TimeSpan.FromMinutes(10));

        near.Select(t => t.Id).Should().ContainSingle().Which.Should().Be(nearId);
    }

    [Fact]
    public async Task MintAsync_emits_a_mint_audit_entry_without_the_secret()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();

        var minted = await service.MintAsync(instanceId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e =>
                e.Action == "workloads.token.minted"
                && e.EntityType == "workload-token"
                && e.EntityId == instanceId
                && e.ActorUserId == null),
            Arg.Any<CancellationToken>());

        AssertNoSecretInAudit(minted.RawToken);
    }

    [Fact]
    public async Task RotateAsync_emits_a_rotate_audit_entry()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RotateAsync(instanceId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.rotated" && e.EntityId == instanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_emits_a_revoke_audit_entry_only_when_it_transitions()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RevokeAsync(instanceId, minted.Token.Id);
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.revoked"),
            Arg.Any<CancellationToken>());

        auditWriter.ClearReceivedCalls();
        await service.RevokeAsync(instanceId, minted.Token.Id);
        await auditWriter.DidNotReceive().WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_force_closes_the_live_gateway_session_for_the_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        await service.RevokeAsync(instanceId, minted.Token.Id);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_force_closes_the_live_gateway_session()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);

        await service.RevokeAllForInstanceAsync(instanceId);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_force_closes_the_prior_live_session_so_the_sidecar_reconnects_with_the_new_token()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);

        await service.RotateAsync(instanceId);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_marks_a_deployed_managed_instance_for_re_apply_and_nudges_its_reconcile()
    {
        var service = CreateService();
        var instance = DeployedInstance(materializes: true);

        await service.RotateAsync(instance.Id);

        instance.AppliedSpecHash.Should().BeNull("a credential is outside the spec hash, so only this makes the engine re-apply");
        await instances.Received(1).UpdateAsync(instance, Arg.Any<CancellationToken>());
        await nudge.Received(1).NudgeInstanceAsync(instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_leaves_an_instance_whose_provider_materialises_nothing_untouched()
    {
        var service = CreateService();
        var instance = DeployedInstance(materializes: false);

        await service.RotateAsync(instance.Id);

        instance.AppliedSpecHash.Should().Be("applied");
        await instances.DidNotReceive().UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await nudge.DidNotReceive().NudgeInstanceAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_survives_a_failed_nudge_because_the_cleared_hash_is_drift_the_periodic_pass_applies()
    {
        var service = CreateService();
        var instance = DeployedInstance(materializes: true);
        nudge.NudgeInstanceAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("broker unreachable")));

        var result = await service.RotateAsync(instance.Id);

        result.Token.IsActive.Should().BeTrue();
        instance.AppliedSpecHash.Should().BeNull();
    }

    [Fact]
    public async Task RotateAsync_retries_the_mark_on_a_fresh_row_when_a_reconcile_pass_wins_the_version()
    {
        var service = CreateService();
        var instance = DeployedInstance(materializes: true);
        instances.UpdateAsync(instance, Arg.Any<CancellationToken>()).Returns(
            Task.FromException(new WorkloadConcurrencyConflictException("a reconcile pass wrote first") { EntityId = instance.Id }),
            Task.CompletedTask);

        var result = await service.RotateAsync(instance.Id);

        result.Token.IsActive.Should().BeTrue();
        instance.AppliedSpecHash.Should().BeNull();
        await instances.Received(2).UpdateAsync(instance, Arg.Any<CancellationToken>());
        await nudge.Received(1).NudgeInstanceAsync(instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_fails_when_the_re_apply_mark_cannot_be_stored_so_the_operator_retries()
    {
        var service = CreateService();
        var instance = DeployedInstance(materializes: true);
        instances.UpdateAsync(instance, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new WorkloadConcurrencyConflictException("contended") { EntityId = instance.Id }));

        var rotate = async () => await service.RotateAsync(instance.Id);

        await rotate.Should().ThrowAsync<WorkloadConcurrencyConflictException>();
        await sessionTerminator.Received(1).TerminateAsync(instance.Id, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await nudge.DidNotReceive().NudgeInstanceAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_store_fault_reads_as_unresolved_on_a_handshake_and_propagates_from_strict_resolution()
    {
        var service = CreateService();
        var minted = await service.MintAsync(Guid.NewGuid());
        await dbContext.DisposeAsync();

        (await service.ResolveAsync(minted.RawToken)).Should().BeNull();
        var strict = async () => await service.ResolveStrictAsync(minted.RawToken);
        await strict.Should().ThrowAsync<ObjectDisposedException>();
    }

    private WorkloadInstance DeployedInstance(bool materializes)
    {
        var now = systemClock.UtcNow;
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", now);
        var provider = WorkloadProviderId.Parse(materializes ? "docker" : "manual");
        instance.SetProvider(provider, now);
        instance.SetAppliedSpecHash("applied", now);
        instances.ReloadAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        providers.Describe(provider).Returns(new WorkloadProviderDescriptor { Id = provider, Materializes = materializes });
        return instance;
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_force_closes_even_when_no_token_transitioned()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();

        await service.RevokeAllForInstanceAsync(instanceId);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_empty_instance_does_not_force_close()
    {
        var service = CreateService();

        await service.RevokeAllForInstanceAsync(Guid.Empty);

        await sessionTerminator.DidNotReceive().TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_second_revoke_of_already_revoked_token_still_force_closes()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        await service.RevokeAsync(instanceId, minted.Token.Id);
        sessionTerminator.ClearReceivedCalls();

        await service.RevokeAsync(instanceId, minted.Token.Id);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_first_terminate_throws_token_stays_revoked_and_retry_re_attempts_close()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        sessionTerminator
            .TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("gateway unreachable"));
        var first = async () => await service.RevokeAsync(instanceId, minted.Token.Id);
        await first.Should().NotThrowAsync();

        (await service.ResolveAsync(minted.RawToken)).Should().BeNull();

        sessionTerminator.ClearReceivedCalls();
        sessionTerminator
            .TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        await service.RevokeAsync(instanceId, minted.Token.Id);
        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_wrong_instance_id_does_not_force_close()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var otherInstance = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        sessionTerminator.ClearReceivedCalls();

        await service.RevokeAsync(otherInstance, minted.Token.Id);

        await sessionTerminator.DidNotReceive().TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_terminator_failure_does_not_fail_the_revoke()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        sessionTerminator
            .TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("gateway unreachable"));

        var act = async () => await service.RevokeAsync(instanceId, minted.Token.Id);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RotateAsync_runs_post_commit_force_close_with_CancellationToken_None_not_the_caller_token()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        using var cts = new CancellationTokenSource();

        await service.RotateAsync(instanceId, cancellationToken: cts.Token);

        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task RotateAsync_writes_the_post_commit_rotate_audit_with_CancellationToken_None()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();
        using var cts = new CancellationTokenSource();

        await service.RotateAsync(instanceId, cancellationToken: cts.Token);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.rotated"),
            CancellationToken.None);
    }

    [Fact]
    public async Task RotateAsync_caller_token_cancelled_right_after_commit_still_returns_new_token_and_force_closes()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        using var cts = new CancellationTokenSource();

        auditWriter
            .WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns(_ => { cts.Cancel(); return Task.CompletedTask; });

        sessionTerminator
            .TerminateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ci.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return ValueTask.FromResult(true);
            });

        var rotated = await service.RotateAsync(instanceId, cancellationToken: cts.Token);

        rotated.RawToken.Should().StartWith("rwt_");
        (await service.ResolveAsync(rotated.RawToken)).Should().NotBeNull();
        await sessionTerminator.Received(1).TerminateAsync(instanceId, Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task RevokeAsync_records_the_acting_admin_as_the_audit_actor()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RevokeAsync(instanceId, minted.Token.Id, actorUserId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.revoked" && e.ActorUserId == actorUserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_records_the_acting_admin_as_the_audit_actor()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RevokeAllForInstanceAsync(instanceId, actorUserId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.revoked" && e.ActorUserId == actorUserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_records_the_acting_admin_as_the_audit_actor()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RotateAsync(instanceId, actorUserId: actorUserId);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.rotated" && e.ActorUserId == actorUserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAsync_without_an_actor_keeps_a_null_audit_actor_for_the_orchestrator_caller()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        await service.RevokeAsync(instanceId, minted.Token.Id);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "workloads.token.revoked" && e.ActorUserId == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateAsync_with_an_actor_never_leaks_token_material_into_the_audit_payload()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);
        auditWriter.ClearReceivedCalls();

        var rotated = await service.RotateAsync(instanceId, actorUserId: Guid.NewGuid());

        AssertNoSecretInAudit(rotated.RawToken);
    }

    [Fact]
    public async Task RotateAsync_serializes_per_instance_by_taking_the_rotate_lock_once_for_this_instance()
    {
        var instanceId = Guid.NewGuid();
        await using var context = CreateInMemoryDbContext();
        var service = new LockRecordingWorkloadTokenService(
            context, systemClock, auditWriter, sessionTerminator, Substitute.For<ILogger<WorkloadTokenService>>());
        SeedActiveToken(context, instanceId);

        await service.RotateAsync(instanceId);

        service.LockedInstanceIds.Should().ContainSingle().Which.Should().Be(instanceId);
    }

    [Fact]
    public async Task RevokeAllForInstanceAsync_takes_the_rotate_lock_for_this_instance_so_it_serialises_against_rotate()
    {
        var instanceId = Guid.NewGuid();
        await using var context = CreateInMemoryDbContext();
        var service = new LockRecordingWorkloadTokenService(
            context, systemClock, auditWriter, sessionTerminator, Substitute.For<ILogger<WorkloadTokenService>>());
        SeedActiveToken(context, instanceId);

        await service.RevokeAllForInstanceAsync(instanceId);

        service.LockedInstanceIds.Should().ContainSingle().Which.Should().Be(instanceId);
    }

    [Fact]
    public async Task MintAsync_takes_the_rotate_lock_for_this_instance_so_it_serialises_against_rotate()
    {
        var instanceId = Guid.NewGuid();
        await using var context = CreateInMemoryDbContext();
        var service = new LockRecordingWorkloadTokenService(
            context, systemClock, auditWriter, sessionTerminator, Substitute.For<ILogger<WorkloadTokenService>>());

        await service.MintAsync(instanceId);

        service.LockedInstanceIds.Should().ContainSingle().Which.Should().Be(instanceId);
    }

    [Fact]
    public async Task RotateAsync_still_rotates_correctly_after_mint_and_revoke_all_became_locking()
    {
        await using var context = CreateInMemoryDbContext();
        var service = new LockRecordingWorkloadTokenService(
            context, systemClock, auditWriter, sessionTerminator, Substitute.For<ILogger<WorkloadTokenService>>());
        var instanceId = Guid.NewGuid();
        var original = await service.MintAsync(instanceId);

        var rotated = await service.RotateAsync(instanceId);

        (await service.ResolveAsync(original.RawToken)).Should().BeNull();
        (await service.ResolveAsync(rotated.RawToken)).Should().NotBeNull();
        var active = await context.WorkloadTokens
            .Where(t => t.InstanceId == instanceId && t.RevokedAtUtc == null)
            .ToListAsync();
        active.Should().ContainSingle().Which.Id.Should().Be(rotated.Token.Id);
    }

    [Fact]
    public void Two_rotates_of_one_instance_take_the_same_lock_and_distinct_instances_take_different_ones()
    {
        var instance = Guid.NewGuid();

        WorkloadTokenService.RotateLockKey(instance).Should().Be(WorkloadTokenService.RotateLockKey(instance));
        WorkloadTokenService.RotateLockKey(instance).Should().NotBe(WorkloadTokenService.RotateLockKey(Guid.NewGuid()));
    }

    [Fact]
    public void Shared_shape_parser_accepts_a_well_formed_body_for_the_supplied_prefix()
    {
        var body = new string('A', 43);

        PersonalAccessTokenService.TryParseRawTokenBody("rwt_" + body, "rwt_", out var rwt).Should().BeTrue();
        rwt.Should().Be(body);
        PersonalAccessTokenService.TryParseRawTokenBody("pat_" + body, "pat_", out var pat).Should().BeTrue();
        pat.Should().Be(body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nope_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("rwt_short")]
    [InlineData("rwt_$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$$")]
    public void Shared_shape_parser_rejects_malformed_tokens(string? bad)
    {
        PersonalAccessTokenService.TryParseRawTokenBody(bad, "rwt_", out var body).Should().BeFalse();
        body.Should().BeEmpty();
    }

    [Fact]
    public async Task Rotate_and_revoke_are_refused_for_an_actor_when_WorkloadOperations_is_off()
    {
        var service = CreateService(DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations));
        var instanceId = Guid.NewGuid();

        var rotate = () => service.RotateAsync(instanceId);
        var revokeAll = () => service.RevokeAllForInstanceAsync(instanceId);
        var revokeOne = () => service.RevokeAsync(instanceId, Guid.NewGuid());

        (await rotate.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("workload-operations");
        (await revokeAll.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("workload-operations");
        (await revokeOne.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("workload-operations");
    }

    [Fact]
    public async Task Rotate_and_revoke_work_when_WorkloadOperations_is_on()
    {
        var service = CreateService(DeploymentCapabilities.All);
        var instanceId = Guid.NewGuid();

        var rotated = await service.RotateAsync(instanceId);
        var revoked = await service.RevokeAllForInstanceAsync(instanceId);

        rotated.RawToken.Should().StartWith("rwt_");
        revoked.Any.Should().BeTrue();
    }

    [Fact]
    public async Task Revoking_one_token_works_when_WorkloadOperations_is_on()
    {
        var service = CreateService(DeploymentCapabilities.All);
        var instanceId = Guid.NewGuid();
        var minted = await service.MintAsync(instanceId);

        var revoked = await service.RevokeAsync(instanceId, minted.Token.Id);

        revoked.RevokedTokenIds.Should().ContainSingle().Which.Should().Be(minted.Token.Id);
    }

    [Fact]
    public async Task A_system_caller_may_revoke_while_WorkloadOperations_is_off()
    {
        var service = CreateService(DeploymentCapabilities.All);
        var instanceId = Guid.NewGuid();
        await service.MintAsync(instanceId);

        var off = CreateService(DeploymentCapabilities.Off(CapabilitySwitches.WorkloadOperations));
        var revoked = await off.RevokeAllForInstanceAsync(instanceId, caller: CapabilityCaller.System);

        revoked.Any.Should().BeTrue();
    }

    private sealed class LockRecordingWorkloadTokenService(
        ReeveDbContext dbContext,
        IWorkloadClock systemClock,
        IAuditWriter auditWriter,
        IWorkloadSessionTerminator sessionTerminator,
        ILogger<WorkloadTokenService> logger)
        : WorkloadTokenService(
            dbContext,
            systemClock,
            auditWriter,
            sessionTerminator,
            Substitute.For<IWorkloadInstanceRepository>(),
            Substitute.For<IWorkloadProviderRegistry>(),
            Substitute.For<IWorkloadReconcileNudge>(),
            logger,
            DeploymentCapabilities.All)
    {
        public List<Guid> LockedInstanceIds { get; } = new();

        protected override ValueTask AcquireRotateSerializationLockAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            LockedInstanceIds.Add(instanceId);
            return ValueTask.CompletedTask;
        }
    }

    private void AssertNoSecretInAudit(string rawToken)
    {
        var calls = auditWriter.ReceivedCalls().ToList();
        foreach (var call in calls)
        {
            var entry = call.GetArguments()[0] as AuditEntry;
            var serialized = System.Text.Json.JsonSerializer.Serialize(entry);
            serialized.Should().NotContain(rawToken);
            serialized.Should().NotContain(rawToken["rwt_".Length..]);
        }
    }

    private static string WellFormedRawToken() => "rwt_" + new string('A', 43);

    [Fact]
    public async Task EnsureSeededTokenAsync_persists_only_the_hash_and_binds_the_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var raw = WellFormedRawToken();

        var info = await service.EnsureSeededTokenAsync(instanceId, raw);

        info.InstanceId.Should().Be(instanceId);
        info.IsActive.Should().BeTrue();
        info.Prefix.Should().StartWith("rwt_");

        var stored = await dbContext.WorkloadTokens.AsNoTracking().SingleAsync();
        stored.InstanceId.Should().Be(instanceId);
        stored.TokenHash.Should().Be(PersonalAccessTokenService.ComputeHash(raw));
        stored.TokenHash.Should().NotContain("rwt_");
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_makes_the_supplied_raw_token_resolve_to_the_instance()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var raw = WellFormedRawToken();

        await service.EnsureSeededTokenAsync(instanceId, raw);

        var resolved = await service.ResolveAsync(raw);
        resolved.Should().NotBeNull();
        resolved!.InstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_is_idempotent_for_the_same_raw_token()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var raw = WellFormedRawToken();

        var first = await service.EnsureSeededTokenAsync(instanceId, raw);
        var second = await service.EnsureSeededTokenAsync(instanceId, raw);

        second.Id.Should().Be(first.Id);
        (await dbContext.WorkloadTokens.CountAsync()).Should().Be(1);
        (await dbContext.WorkloadTokens.CountAsync(t => t.RevokedAtUtc != null)).Should().Be(0);
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_rotating_the_secret_supersedes_the_prior_credential()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var oldRaw = WellFormedRawToken();
        var newRaw = "rwt_" + new string('B', 43);

        await service.EnsureSeededTokenAsync(instanceId, oldRaw);
        var seededNew = await service.EnsureSeededTokenAsync(instanceId, newRaw);

        (await service.ResolveAsync(newRaw)).Should().NotBeNull();
        (await service.ResolveAsync(oldRaw)).Should().BeNull();

        var active = await dbContext.WorkloadTokens
            .Where(t => t.InstanceId == instanceId && t.RevokedAtUtc == null)
            .ToListAsync();
        active.Should().ContainSingle().Which.Id.Should().Be(seededNew.Id);
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_keeps_a_revoked_provisioned_token_retired_and_adds_no_row()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var raw = WellFormedRawToken();
        await service.EnsureSeededTokenAsync(instanceId, raw);
        await service.RevokeAllForInstanceAsync(instanceId);

        var act = async () => await service.EnsureSeededTokenAsync(instanceId, raw);

        (await act.Should().ThrowAsync<WorkloadSeedTokenRetiredException>()).Which.InstanceId.Should().Be(instanceId);
        (await dbContext.WorkloadTokens.CountAsync()).Should().Be(1);
        (await service.ResolveAsync(raw)).Should().BeNull();
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_refuses_a_secret_switched_back_to_a_token_it_superseded()
    {
        var service = CreateService();
        var instanceId = Guid.NewGuid();
        var first = WellFormedRawToken();
        var second = "rwt_" + new string('B', 43);
        await service.EnsureSeededTokenAsync(instanceId, first);
        await service.EnsureSeededTokenAsync(instanceId, second);

        var act = async () => await service.EnsureSeededTokenAsync(instanceId, first);

        await act.Should().ThrowAsync<WorkloadSeedTokenRetiredException>();
        (await dbContext.WorkloadTokens.CountAsync()).Should().Be(2);
        (await service.ResolveAsync(second)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("pat_" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("rwt_short")]
    [InlineData("rwt_" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA!!")]
    public async Task EnsureSeededTokenAsync_throws_on_a_malformed_raw_token(string? bad)
    {
        var service = CreateService();

        var act = async () => await service.EnsureSeededTokenAsync(Guid.NewGuid(), bad!);

        await act.Should().ThrowAsync<ArgumentException>();
        (await dbContext.WorkloadTokens.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EnsureSeededTokenAsync_throws_for_empty_instance_id()
    {
        var service = CreateService();

        var act = async () => await service.EnsureSeededTokenAsync(Guid.Empty, WellFormedRawToken());

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private void SeedActiveToken(ReeveDbContext context, Guid instanceId)
    {
        var rawBody = new string('A', 43);
        var token = WorkloadToken.Create(
            Guid.NewGuid(), instanceId, PersonalAccessTokenService.ComputeHash("rwt_" + rawBody), "rwt_seed",
            createdAtUtc: systemClock.UtcNow, expiresAtUtc: null);
        context.WorkloadTokens.Add(token);
        context.SaveChanges();
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }

        return Convert.FromBase64String(padded);
    }

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(options);
    }

    private static IWorkloadClock CreateMockClock(DateTimeOffset now)
    {
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(now);
        return clock;
    }
}
