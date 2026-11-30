using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class BackupCodeServiceTests
{
    private static ReeveDbContext CreateInMemoryDbContext(FaultingSaveInterceptor? faults = null)
    {
        var builder = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString());
        if (faults is not null)
        {
            builder.AddInterceptors(faults);
        }

        return new ReeveDbContext(builder.Options);
    }

    private static (BackupCodeService service, ReeveDbContext dbContext, Guid userId) CreateService(
        FaultingSaveInterceptor? faults = null, bool productionCost = false)
    {
        var dbContext = CreateInMemoryDbContext(faults);
        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "backup_user", "Backup User", "backup@test.local", UserStatus.Active, false));
        dbContext.SaveChanges();

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var service = productionCost
            ? new BackupCodeService(dbContext, clock, DeploymentCapabilities.All)
            : CheapHashing.BackupCodes(dbContext, clock);
        return (service, dbContext, userId);
    }

    private static async Task SeedConfirmedTotpAsync(ReeveDbContext dbContext, Guid userId)
    {
        var enrollment = UserTotpEnrollment.Create(Guid.NewGuid(), userId, [1, 2, 3, 4], DateTimeOffset.UtcNow);
        enrollment.Confirm(DateTimeOffset.UtcNow);
        dbContext.UserTotpEnrollments.Add(enrollment);
        await dbContext.SaveChangesAsync();
    }

    private static async Task SeedPasskeyAsync(ReeveDbContext dbContext, Guid userId, bool revoked = false)
    {
        var credential = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: Guid.NewGuid().ToByteArray(),
            publicKey: new byte[32],
            signCount: 0,
            aaGuid: null,
            transports: ["internal"],
            friendlyName: "Phone",
            attestationFormat: "none",
            userVerified: true,
            createdAtUtc: DateTimeOffset.UtcNow);

        if (revoked)
        {
            credential.Revoke(DateTimeOffset.UtcNow);
        }

        dbContext.UserWebAuthnCredentials.Add(credential);
        await dbContext.SaveChangesAsync();
    }


    [Theory]
    [InlineData(ContentionFailures.Ef10SaveChanges)]
    [InlineData(ContentionFailures.Ef11SaveChanges)]
    public async Task TryConsumeAsync_surfaces_a_deadlock_from_the_first_save(string shape)
    {
        var faults = new FaultingSaveInterceptor();
        var (service, _, userId) = CreateService(faults);
        var codes = await service.EnsureCodesAsync(userId);
        faults.Fault = ContentionFailures.Of(shape, PostgresErrorCodes.DeadlockDetected);

        var act = () => service.TryConsumeAsync(userId, codes[0]);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(faults.Fault);
        faults.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task EnsureCodesAsync_mints_ten_codes_for_an_account_that_has_none()
    {
        var (service, dbContext, userId) = CreateService();

        var codes = await service.EnsureCodesAsync(userId);

        codes.Should().HaveCount(10, "a first enrolment must mint the full sheet of ten");
        codes.Should().OnlyHaveUniqueItems();
        foreach (var code in codes)
        {
            code.Should().MatchRegex(@"^[A-Z2-9]{5}-[A-Z2-9]{5}$",
                "the extracted generator must keep the XXXXX-XXXXX shape and 32-symbol alphabet");
        }

        var stored = await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId);
        stored.RemainingCount.Should().Be(10);
    }

    [Fact]
    public async Task EnsureCodesAsync_stores_only_salted_hashes_never_the_raw_codes()
    {
        var (service, dbContext, userId) = CreateService();

        var codes = await service.EnsureCodesAsync(userId);
        var stored = await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId);

        foreach (var code in codes)
        {
            stored.CodesJson.Should().NotContain(code,
                "a raw code must never be persisted");
            stored.CodesJson.Should().NotContain(code.Replace("-", string.Empty),
                "nor its normalised form");
        }

        var entries = stored.GetCodes();
        entries.Select(e => e.Salt).Should().OnlyHaveUniqueItems(
            "each code carries its OWN salt — a shared salt would let equal codes be spotted across users");
        entries.Select(e => e.Hash).Should().OnlyHaveUniqueItems();
    }


    [Fact]
    public async Task EnsureCodesAsync_leaves_an_existing_set_intact_and_a_first_mint_code_still_verifies()
    {
        var (service, dbContext, userId) = CreateService();

        var firstMint = await service.EnsureCodesAsync(userId);
        firstMint.Should().HaveCount(10);
        var hashesAfterFirst = (await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId))
            .GetCodes().Select(c => c.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray();

        var secondMint = await service.EnsureCodesAsync(userId);

        secondMint.Should().BeEmpty(
            "an account holding unused codes must be told 'nothing minted' so the caller shows no sheet");

        var hashesAfterSecond = (await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId))
            .GetCodes().Select(c => c.Hash).OrderBy(h => h, StringComparer.Ordinal).ToArray();
        hashesAfterSecond.Should().Equal(hashesAfterFirst,
            "the stored hashes must be byte-identical — a regenerated set would differ in every entry");

        var redeemed = await service.TryConsumeAsync(userId, firstMint[0]);
        redeemed.Should().BeTrue(
            "a code from the FIRST mint must still work after the second enrolment — this is the "
            + "user's written-down sheet, and regenerating would have silently voided it");
    }

    [Fact]
    public async Task EnsureCodesAsync_mints_a_fresh_set_once_every_code_has_been_spent()
    {
        var (service, _, userId) = CreateService();

        var first = await service.EnsureCodesAsync(userId);
        foreach (var code in first)
        {
            (await service.TryConsumeAsync(userId, code)).Should().BeTrue();
        }

        var second = await service.EnsureCodesAsync(userId);

        second.Should().HaveCount(10,
            "an exhausted set protects nothing, so the next enrolment may safely mint a new one");
        second.Should().NotIntersectWith(first);
    }


    [Fact]
    public async Task RegenerateAsync_replaces_a_live_set_and_the_old_codes_stop_redeeming()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedConfirmedTotpAsync(dbContext, userId);
        var oldCodes = await service.EnsureCodesAsync(userId);

        var fresh = await service.RegenerateAsync(userId);

        fresh.Should().HaveCount(10);
        fresh.Should().NotIntersectWith(oldCodes);
        (await service.TryConsumeAsync(userId, oldCodes[0])).Should().BeFalse(
            "regeneration invalidates the previous sheet — that is the point of it");
    }

    [Fact]
    public async Task RegenerateAsync_refuses_when_no_confirmed_factor_remains()
    {
        var (service, _, userId) = CreateService();

        var act = async () => await service.RegenerateAsync(userId);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task RegenerateAsync_refuses_when_the_only_totp_enrolment_is_unconfirmed()
    {
        var (service, dbContext, userId) = CreateService();
        dbContext.UserTotpEnrollments.Add(
            UserTotpEnrollment.Create(Guid.NewGuid(), userId, [1, 2, 3, 4], DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = async () => await service.RegenerateAsync(userId);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task RegenerateAsync_serves_a_passkey_only_account()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedPasskeyAsync(dbContext, userId);

        var fresh = await service.RegenerateAsync(userId);

        fresh.Should().HaveCount(10);
        (await service.TryConsumeAsync(userId, fresh[0])).Should().BeTrue();
    }

    [Fact]
    public async Task RegenerateAsync_mints_for_an_account_that_has_no_set_at_all()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedConfirmedTotpAsync(dbContext, userId);

        var fresh = await service.RegenerateAsync(userId);

        fresh.Should().HaveCount(10);
        (await service.GetRemainingCountAsync(userId)).Should().Be(10);
    }

    [Fact]
    public async Task A_regenerated_set_survives_PruneIfNoFactorsRemainAsync()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedConfirmedTotpAsync(dbContext, userId);
        var fresh = await service.RegenerateAsync(userId);

        (await service.PruneIfNoFactorsRemainAsync(userId)).Should().BeFalse();
        (await service.TryConsumeAsync(userId, fresh[0])).Should().BeTrue();
    }

    [Fact]
    public async Task EnsureCodesAsync_still_refuses_to_replace_a_live_set()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedConfirmedTotpAsync(dbContext, userId);
        var oldCodes = await service.EnsureCodesAsync(userId);

        (await service.EnsureCodesAsync(userId)).Should().BeEmpty();
        (await service.TryConsumeAsync(userId, oldCodes[0])).Should().BeTrue();
    }

    [Fact]
    public async Task Regeneration_audits_the_count_and_never_the_code_material()
    {
        var (service, dbContext, userId) = CreateService();
        await SeedConfirmedTotpAsync(dbContext, userId);

        var codes = await service.RegenerateAsync(userId);

        var rows = await dbContext.AuditEntries.ToListAsync();

        rows.Should().ContainSingle(r => r.EventType == "auth.2fa.backup_codes_regenerated");

        var serialised = System.Text.Json.JsonSerializer.Serialize(rows.Select(r => new { r.EventType, r.Description, r.MetadataJson }));
        foreach (var code in codes)
        {
            serialised.Should().NotContain(code, "no raw code may reach the audit trail");
        }

        var stored = await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId);
        foreach (var entry in stored.GetCodes())
        {
            serialised.Should().NotContain(entry.Hash, "nor any stored hash");
        }
    }


    [Fact]
    public async Task TryConsumeAsync_accepts_a_code_once_and_refuses_it_afterwards()
    {
        var (service, _, userId) = CreateService(productionCost: true);
        var codes = await service.EnsureCodesAsync(userId);

        (await service.TryConsumeAsync(userId, codes[0])).Should().BeTrue();
        (await service.TryConsumeAsync(userId, codes[0])).Should().BeFalse(
            "backup codes are single-shot");
        (await service.GetRemainingCountAsync(userId)).Should().Be(9);
    }

    [Fact]
    public async Task TryConsumeAsync_normalises_case_and_surrounding_whitespace()
    {
        var (service, _, userId) = CreateService();
        var codes = await service.EnsureCodesAsync(userId);

        var typedByHand = "  " + codes[0].ToLowerInvariant() + "  ";

        (await service.TryConsumeAsync(userId, typedByHand)).Should().BeTrue(
            "a user retyping a code from paper should not be defeated by case or stray spaces");
    }

    [Fact]
    public async Task TryConsumeAsync_refuses_an_unknown_code_and_a_user_with_no_set()
    {
        var (service, _, userId) = CreateService();

        (await service.TryConsumeAsync(userId, "AAAAA-BBBBB")).Should().BeFalse(
            "no set exists yet");

        await service.EnsureCodesAsync(userId);
        (await service.TryConsumeAsync(userId, "AAAAA-BBBBB")).Should().BeFalse();
        (await service.GetRemainingCountAsync(userId)).Should().Be(10,
            "a failed attempt must not consume anything");
    }

    [Fact]
    public async Task HasUnusedCodesAsync_tracks_the_remaining_count()
    {
        var (service, _, userId) = CreateService();

        (await service.HasUnusedCodesAsync(userId)).Should().BeFalse();

        var codes = await service.EnsureCodesAsync(userId);
        (await service.HasUnusedCodesAsync(userId)).Should().BeTrue();

        foreach (var code in codes)
        {
            await service.TryConsumeAsync(userId, code);
        }

        (await service.HasUnusedCodesAsync(userId)).Should().BeFalse(
            "an exhausted set must not be offered as a login method that can only fail");
    }


    [Fact]
    public async Task PruneIfNoFactorsRemainAsync_keeps_the_codes_while_a_passkey_remains()
    {
        var (service, dbContext, userId) = CreateService();
        await service.EnsureCodesAsync(userId);
        await SeedPasskeyAsync(dbContext, userId);

        var pruned = await service.PruneIfNoFactorsRemainAsync(userId);

        pruned.Should().BeFalse();
        (await service.GetRemainingCountAsync(userId)).Should().Be(10,
            "a passkey-only account still needs its recovery codes — this is the reverse-case gap");
    }

    [Fact]
    public async Task PruneIfNoFactorsRemainAsync_keeps_the_codes_while_a_confirmed_totp_remains()
    {
        var (service, dbContext, userId) = CreateService();
        await service.EnsureCodesAsync(userId);
        await SeedConfirmedTotpAsync(dbContext, userId);

        var pruned = await service.PruneIfNoFactorsRemainAsync(userId);

        pruned.Should().BeFalse();
        (await service.GetRemainingCountAsync(userId)).Should().Be(10);
    }

    [Fact]
    public async Task PruneIfNoFactorsRemainAsync_ignores_a_revoked_passkey()
    {
        var (service, dbContext, userId) = CreateService();
        await service.EnsureCodesAsync(userId);
        await SeedPasskeyAsync(dbContext, userId, revoked: true);

        var pruned = await service.PruneIfNoFactorsRemainAsync(userId);

        pruned.Should().BeTrue(
            "a revoked credential is not a factor — treating it as one would strand the code set "
            + "forever and suppress minting on the user's next enrolment");
        (await service.GetRemainingCountAsync(userId)).Should().Be(0);
    }

    [Fact]
    public async Task PruneIfNoFactorsRemainAsync_deletes_the_set_when_no_factor_is_left()
    {
        var (service, dbContext, userId) = CreateService();
        await service.EnsureCodesAsync(userId);

        var pruned = await service.PruneIfNoFactorsRemainAsync(userId);

        pruned.Should().BeTrue();
        (await dbContext.UserBackupCodeSets.AnyAsync(s => s.UserId == userId)).Should().BeFalse();
        (await dbContext.AuditEntries.SingleAsync(e => e.EventType == "auth.2fa.backup_codes_cleared")).UserId.Should().Be(userId);
    }

    [Fact]
    public async Task PruneIfNoFactorsRemainAsync_is_a_no_op_for_a_user_with_no_set()
    {
        var (service, _, userId) = CreateService();

        (await service.PruneIfNoFactorsRemainAsync(userId)).Should().BeFalse();
    }


    [Fact]
    public async Task Minting_audits_the_count_and_never_the_code_material()
    {
        var (service, dbContext, userId) = CreateService();

        var codes = await service.EnsureCodesAsync(userId);

        var rows = await dbContext.AuditEntries.ToListAsync();

        rows.Should().ContainSingle(r => r.EventType == "auth.2fa.backup_codes_generated");

        var serialised = System.Text.Json.JsonSerializer.Serialize(rows.Select(r => new { r.EventType, r.Description, r.MetadataJson }));
        foreach (var code in codes)
        {
            serialised.Should().NotContain(code, "no raw code may reach the audit trail");
        }

        var stored = await dbContext.UserBackupCodeSets.SingleAsync(s => s.UserId == userId);
        foreach (var entry in stored.GetCodes())
        {
            serialised.Should().NotContain(entry.Hash, "nor any stored hash");
        }
    }
}
