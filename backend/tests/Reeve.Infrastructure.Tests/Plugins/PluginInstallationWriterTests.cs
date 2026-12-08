using AwesomeAssertions;
using NSubstitute;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallationWriterTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private readonly ReeveDbContext db;

    public PluginInstallationWriterTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_first_install_creates_the_record()
    {
        var repositoryId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", actorId, Now, default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.PluginTypeId.Should().Be("my-plugin");
        record.InstalledVersion.Should().Be("1.0.0");
        record.InstalledByUserId.Should().Be(actorId);
    }

    [Fact]
    public async Task An_update_moves_the_existing_record_instead_of_adding_one()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.NewGuid(), Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.1.0");
        record.UpdatedAtUtc.Should().Be(Now.AddHours(1));
        record.InstalledUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_differently_cased_type_id_moves_the_same_record()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "My-Plugin", "2.0.0", Guid.NewGuid(), Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("2.0.0");
    }

    [Fact]
    public async Task The_same_type_from_another_repository_is_its_own_record()
    {
        await PluginInstallationWriter.UpsertAsync(db, Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(db, Guid.NewGuid(), "my-plugin", "3.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        (await db.PluginInstallations.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Retiring_the_other_sources_leaves_only_the_switched_to_repository_speaking_for_the_type()
    {
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(db, from, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await PluginInstallationWriter.UpsertAsync(db, Guid.NewGuid(), "other-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        db.PluginGrants.Add(new PluginGrant(from, "my-plugin", [], [], [], Now));
        db.PluginGrants.Add(new PluginGrant(to, "my-plugin", [], [], [], Now));
        var otherTypeGrant = new PluginGrant(from, "other-plugin", [], [], [], Now);
        db.PluginGrants.Add(otherTypeGrant);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(db, to, "my-plugin", "2.0.0", Guid.NewGuid(), Now.AddMinutes(1), default);
        await PluginInstallationWriter.RetireOtherSourcesAsync(db, to, "my-plugin", default);
        await db.SaveChangesAsync();

        var rows = await db.PluginInstallations.AsNoTracking().ToListAsync();
        rows.Where(r => r.PluginTypeId == "my-plugin").Should().ContainSingle().Which.RepositoryId.Should().Be(to);
        rows.Should().Contain(r => r.PluginTypeId == "other-plugin", "another type's installation is not touched");
        var grants = await db.PluginGrants.AsNoTracking().ToListAsync();
        grants.Should().HaveCount(2, "only the retired source's grant goes; the new source's and other types' stay");
        grants.Should().Contain(g => g.RepositoryId == to && g.PluginTypeId == "my-plugin");
        grants.Should().Contain(g => g.RepositoryId == from && g.PluginTypeId == "other-plugin");
    }

    [Fact]
    public async Task Retiring_the_other_sources_keeps_the_subscription_on_the_new_repository()
    {
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        var subscription = await SubscribedWithParkAsync(from, PluginAnomalyCodes.SourceRepositoryChanged);

        await PluginInstallationWriter.UpsertAsync(db, to, "my-plugin", "2.0.0", Guid.NewGuid(), Now.AddMinutes(1), default);
        await PluginInstallationWriter.RetireOtherSourcesAsync(db, to, "my-plugin", default);
        await db.SaveChangesAsync();

        subscription.RepositoryId.Should().Be(to);
        (await PluginInstallationWriter.HoldsOtherSourceAsync(db, to, "my-plugin", default)).Should().BeFalse();
    }

    private async Task<PluginAutoUpdateSubscription> SubscribedWithParkAsync(Guid repositoryId, string parkedCode)
    {
        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        var subscription = new PluginAutoUpdateSubscription(Guid.NewGuid(), "my-plugin", repositoryId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestMinor, Now);
        subscription.SetPendingApproval("1.1.0",
            AutoUpdateParkAnomalies.Serialize([new PluginUpdateAnomaly(parkedCode, "Critical", "a", "b")]), Now);
        db.PluginAutoUpdateSubscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return subscription;
    }

    [Theory]
    [InlineData(PluginAnomalyCodes.SourceRepositoryChanged)]
    [InlineData(PluginAnomalyCodes.LoaderChanged)]
    public async Task A_committed_source_switch_retargets_the_subscription_and_clears_its_park(string parkedFor)
    {
        var from = Guid.NewGuid();
        var to = Guid.NewGuid();
        var subscription = await SubscribedWithParkAsync(from, parkedFor);

        await PluginInstallationWriter.UpsertAsync(db, to, "my-plugin", "1.0.0", Guid.NewGuid(), Now.AddMinutes(1), default);
        await db.SaveChangesAsync();

        subscription.RepositoryId.Should().Be(to, "the subscription follows the repository the type is now installed from");
        subscription.PendingApprovalVersion.Should().BeNull("a park judged against the old repository's release is stale after the switch");
    }

    [Fact]
    public async Task An_install_from_the_same_repository_keeps_a_park_the_new_baseline_still_permits()
    {
        var repositoryId = Guid.NewGuid();
        var subscription = await SubscribedWithParkAsync(repositoryId, PluginAnomalyCodes.LoaderChanged);

        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now.AddMinutes(1), default);
        await db.SaveChangesAsync();

        subscription.PendingApprovalVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task An_update_keeps_the_actor_who_first_installed_the_plugin()
    {
        var repositoryId = Guid.NewGuid();
        var firstInstaller = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(db, repositoryId, "my-plugin", "1.0.0", firstInstaller, Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.NewGuid(), Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledByUserId.Should().Be(firstInstaller);
    }

    [Fact]
    public async Task An_upsert_for_the_bundled_sentinel_writes_no_row_and_returns_null()
    {
        var result = await PluginInstallationWriter.UpsertAsync(
            db, PluginGrant.BundledRepositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);

        result.Should().BeNull("a bundled plugin ships in the image and has no installation row to write");
        (await db.PluginInstallations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_first_install_records_the_verdict_the_verifier_reached()
    {
        var repositoryId = Guid.NewGuid();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be("key-a");
    }

    [Fact]
    public async Task An_update_moves_the_verdict_with_the_version()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.NewGuid(), Now.AddHours(1), default,
            SignatureStatus.Unsigned, null);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Unsigned);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull("a downgrade to unsigned must not leave a green badge");
    }

    [Fact]
    public async Task A_version_move_with_no_verdict_drops_the_one_it_no_longer_describes()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.1.0");
        record.UpdatedAtUtc.Should().Be(Now.AddHours(1));
        record.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull("nothing verified the version now on the record");
    }

    [Fact]
    public async Task A_version_move_carrying_a_verdict_records_both_and_moves_the_precedence_key()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Unsigned, null);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.NewGuid(), Now.AddHours(1), default,
            SignatureStatus.Verified, "key-b");
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.1.0");
        record.UpdatedAtUtc.Should().Be(Now.AddHours(1));
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be("key-b");
    }

    [Fact]
    public async Task Re_verifying_the_recorded_version_records_the_verdict_without_moving_the_precedence_key()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now.AddHours(1), default,
            SignatureStatus.Unsigned, null);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Unsigned);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull();
        record.UpdatedAtUtc.Should().Be(Now, "re-verifying an unchanged version installed nothing");
    }

    [Fact]
    public async Task Re_asserting_the_recorded_version_with_no_verdict_leaves_the_row_alone()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.0.0");
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be("key-a");
        record.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task Re_installing_the_version_a_losing_row_holds_does_not_make_it_speak_for_the_type()
    {
        var winner = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
        var loser = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
        await PluginInstallationWriter.UpsertAsync(db, loser, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await PluginInstallationWriter.UpsertAsync(
            db, winner, "my-plugin", "2.0.0", Guid.NewGuid(), Now.AddHours(1), default);
        await db.SaveChangesAsync();
        var rows = await db.PluginInstallations.ToListAsync();
        PluginInstallationPrecedence.Pick(rows, "my-plugin")!.RepositoryId.Should().Be(winner);

        await PluginInstallationWriter.UpsertAsync(
            db, loser, "my-plugin", "1.0.0", Guid.NewGuid(), Now.AddHours(2), default);
        await db.SaveChangesAsync();

        PluginInstallationPrecedence.Pick(await db.PluginInstallations.ToListAsync(), "my-plugin")!
            .RepositoryId.Should().Be(winner, "re-upserting an unchanged version is not an installation");
    }

    [Fact]
    public async Task A_version_differing_only_in_case_is_a_different_version()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "2.0.0-Beta", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "2.0.0-beta", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("2.0.0-beta");
        record.UpdatedAtUtc.Should().Be(Now.AddHours(1));
    }

    [Fact]
    public async Task A_padded_repeat_of_the_recorded_version_is_the_same_version()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "  1.0.0  ", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.0.0");
        record.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task A_first_install_with_no_verdict_leaves_the_row_unknown()
    {
        var repositoryId = Guid.NewGuid();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull();
    }

    [Fact]
    public async Task A_version_move_with_no_verdict_adopts_the_one_staged_for_that_version()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        var staged = await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();
        staged.Should().BeTrue();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.1.0");
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be("key-b", "the staged key verified the version now on the record");
    }

    [Fact]
    public async Task A_verdict_staged_for_another_version_is_not_adopted()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.2.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.2.0");
        record.SignatureStatus.Should().Be(SignatureStatus.Unknown);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull("nothing verified the version now on the record");
    }

    [Fact]
    public async Task An_adopted_verdict_is_not_replayed_onto_a_later_move_to_the_same_version()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.Empty, Now.AddHours(2), default);
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(3), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Unknown, "the staging was spent by the first move");
    }

    [Fact]
    public async Task A_staged_unsigned_verdict_lands_as_unsigned_rather_than_unknown()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Unsigned, null, default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Unsigned);
        record.VerifyingPublicKeyMlDsa65.Should().BeNull("a non-Verified verdict carries no key");
    }

    [Fact]
    public async Task A_supplied_verdict_wins_over_a_staged_one()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default);
        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.NewGuid(), Now.AddHours(1), default,
            SignatureStatus.VerificationFailed, null);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public async Task Re_verifying_the_recorded_version_leaves_a_staging_for_a_later_one_intact()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.SetSignature(SignatureStatus.Unsigned, null);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        record = await db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be("key-b");
    }

    [Fact]
    public async Task Staging_a_verdict_for_a_type_this_repository_never_installed_writes_nothing()
    {
        var staged = await PluginInstallationWriter.StageVerdictAsync(
            db, Guid.NewGuid(), "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        staged.Should().BeFalse();
        (await db.PluginInstallations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Staging_a_verdict_does_not_restamp_the_row()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            SignatureStatus.Verified, "key-a");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.StageVerdictAsync(
            db, repositoryId, "my-plugin", "1.1.0", SignatureStatus.Verified, "key-b", default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.UpdatedAtUtc.Should().Be(Now, "staging a verdict installs nothing");
        record.InstalledVersion.Should().Be("1.0.0");
        record.SignatureStatus.Should().Be(SignatureStatus.Verified, "the live verdict still describes 1.0.0");
    }

    private const string DigestA = "aa11bb22cc33dd44ee55ff6677889900aabbccddeeff00112233445566778899";
    private const string DigestB = "bb22cc33dd44ee55ff6677889900aabbccddeeff001122334455667788990011";

    [Fact]
    public async Task A_first_install_records_the_artifact_snapshot_it_was_given()
    {
        var repositoryId = Guid.NewGuid();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            artifactSha256: DigestA, artifactManifestJson: """{"pluginTypeId":"my-plugin"}""");
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.ArtifactSha256.Should().Be(DigestA);
        record.ArtifactManifestJson.Should().Be("""{"pluginTypeId":"my-plugin"}""");
    }

    [Fact]
    public async Task Re_recording_the_snapshot_for_the_same_version_does_not_move_the_precedence_key()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default, artifactSha256: DigestA);
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now.AddHours(1), default,
            artifactSha256: DigestB);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.ArtifactSha256.Should().Be(DigestB, "the re-install put these bytes, so this is the object to find");
        record.UpdatedAtUtc.Should().Be(Now, "recording what was installed is not a version change");
    }

    [Fact]
    public async Task A_version_move_with_no_snapshot_drops_the_one_it_no_longer_describes()
    {
        var repositoryId = Guid.NewGuid();
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), Now, default,
            artifactSha256: DigestA, artifactManifestJson: """{"version":"1.0.0"}""");
        await db.SaveChangesAsync();

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, "my-plugin", "1.1.0", Guid.Empty, Now.AddHours(1), default);
        await db.SaveChangesAsync();

        var record = await db.PluginInstallations.SingleAsync();
        record.InstalledVersion.Should().Be("1.1.0");
        record.ArtifactSha256.Should().BeNull("null re-pulls, a stale digest serves the wrong version's bytes");
        record.ArtifactManifestJson.Should().BeNull();
    }

    private PluginAutoUpdateSubscription Subscribe(
        string baseline, PluginAutoUpdateMode mode = PluginAutoUpdateMode.FollowLatestMinor, string typeId = "my-plugin")
    {
        var sub = new PluginAutoUpdateSubscription(Guid.NewGuid(), typeId, Guid.NewGuid(), baseline, mode, Now);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();
        return sub;
    }

    private async Task InstallAsync(
        string version, string typeId = "my-plugin", Guid? repositoryId = null, int atHour = 0,
        Reeve.Application.Auditing.IAuditWriter? audit = null)
    {
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId ?? RepositoryId, typeId, version, Guid.NewGuid(), Now.AddHours(atHour), default,
            audit: audit);
        await db.SaveChangesAsync();
    }

    private static readonly Guid RepositoryId = Guid.NewGuid();

    [Fact]
    public async Task Installing_a_new_major_moves_the_subscription_baseline_and_last_applied_version()
    {
        await InstallAsync("3.10.0");
        var sub = Subscribe("3.10.0");

        await InstallAsync("4.0.0");

        sub.BaselineVersion.Should().Be("4.0.0");
        sub.LastAppliedVersion.Should().Be("4.0.0");
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "4.1.0").Should().BeTrue();
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "3.10.1").Should().BeFalse();
    }

    [Fact]
    public async Task A_first_install_moves_a_subscription_row_that_has_no_installation_yet()
    {
        var sub = Subscribe("3.10.0");

        await InstallAsync("4.0.0");

        sub.BaselineVersion.Should().Be("4.0.0");
    }

    [Fact]
    public async Task A_rollback_within_the_followed_line_does_not_re_offer_the_version_rolled_back_from()
    {
        await InstallAsync("4.1.0");
        var sub = Subscribe("4.1.0");

        await InstallAsync("4.0.0");

        sub.BaselineVersion.Should().Be("4.1.0");
        sub.LastAppliedVersion.Should().Be("4.0.0");
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "4.1.0").Should().BeFalse();
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "4.2.0").Should().BeTrue();
    }

    [Fact]
    public async Task A_rollback_across_a_major_follows_the_line_now_running()
    {
        await InstallAsync("4.1.0");
        var sub = Subscribe("4.1.0");

        await InstallAsync("3.10.0");

        sub.BaselineVersion.Should().Be("3.10.0");
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "4.2.0").Should().BeFalse();
        AutoUpdateMatcher.Permits(sub.Mode, sub.BaselineVersion, "3.10.1").Should().BeTrue();
    }

    [Fact]
    public async Task Installing_the_parked_version_retires_the_park_but_a_newer_park_survives()
    {
        await InstallAsync("4.0.0");
        var spent = Subscribe("4.0.0");
        spent.SetPendingApproval("4.1.0", "[]", Now);

        await InstallAsync("4.1.0");
        spent.PendingApprovalVersion.Should().BeNull();

        spent.SetPendingApproval("4.3.0", "[]", Now);
        await InstallAsync("4.2.0");
        spent.PendingApprovalVersion.Should().Be("4.3.0");
    }

    [Fact]
    public async Task Another_types_subscription_is_not_moved()
    {
        await InstallAsync("3.10.0");
        var other = Subscribe("1.0.0", typeId: "other-plugin");

        await InstallAsync("4.0.0");

        other.BaselineVersion.Should().Be("1.0.0");
        other.LastAppliedVersion.Should().BeNull();
    }

    [Fact]
    public async Task A_differently_cased_type_id_still_finds_the_subscription()
    {
        await InstallAsync("3.10.0");
        var sub = Subscribe("3.10.0");

        await InstallAsync("4.0.0", typeId: "My-Plugin");

        sub.BaselineVersion.Should().Be("4.0.0");
    }

    [Fact]
    public async Task Re_asserting_the_row_that_does_not_speak_for_the_type_leaves_the_baseline_alone()
    {
        var other = Guid.NewGuid();
        await InstallAsync("3.0.0", repositoryId: other, atHour: 0);
        await InstallAsync("4.0.0", atHour: 1);
        var sub = Subscribe("4.0.0");

        await InstallAsync("3.0.0", repositoryId: other, atHour: 2);

        sub.BaselineVersion.Should().Be("4.0.0");
        sub.LastAppliedVersion.Should().Be("4.0.0");
    }

    [Fact]
    public async Task Retiring_a_spent_park_through_an_install_is_audited()
    {
        var audit = NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        await InstallAsync("4.0.0");
        var sub = Subscribe("4.0.0");
        sub.SetPendingApproval("4.1.0", "[]", Now);

        await InstallAsync("4.1.0", audit: audit);

        await audit.Received(1).WriteAsync(
            NSubstitute.Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.autoupdate.park_superseded"),
            NSubstitute.Arg.Any<CancellationToken>());
    }
}
