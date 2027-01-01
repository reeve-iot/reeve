using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallationVerifiedBadgeTests
{
    private const string TypeId = "acme.thermostat";
    private static readonly string TrustedKey = Convert.ToBase64String(Enumerable.Repeat((byte)0, 1952).ToArray());
    private static readonly string ForeignKey = Convert.ToBase64String(Enumerable.Repeat((byte)2, 1952).ToArray());

    private static readonly Guid Repo = Guid.Parse("2c4a8f10-3d6b-4f21-9a77-5b0e1c8d4a63");

    private static IReadOnlySet<string> Trusted(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.Ordinal);

    private static PluginInstallation Verified(string typeId, string? key, DateTimeOffset stamp)
    {
        var installation = new PluginInstallation(Repo, typeId, "1.0.0", Guid.NewGuid(), stamp);
        installation.SetSignature(SignatureStatus.Verified, key);
        return installation;
    }

    [Fact]
    public void A_type_with_no_installation_record_is_not_verified()
    {
        PluginManagementService.IsVerified(installation: null, Trusted(TrustedKey)).Should().BeFalse();
    }

    [Fact]
    public void A_verified_artifact_signed_by_a_trusted_key_is_verified()
    {
        var row = Verified(TypeId, TrustedKey, DateTimeOffset.UnixEpoch);

        PluginManagementService.IsVerified(row, Trusted(TrustedKey)).Should().BeTrue();
    }

    [Fact]
    public void A_verified_artifact_signed_by_an_untrusted_key_is_not_verified()
    {
        var row = Verified(TypeId, ForeignKey, DateTimeOffset.UnixEpoch);

        PluginManagementService.IsVerified(row, Trusted(TrustedKey)).Should().BeFalse(
            "a signature that checks out under someone else's key says nothing about this operator's trust");
    }

    [Fact]
    public void An_unsigned_artifact_is_not_verified_even_with_the_key_configured()
    {
        var installation = new PluginInstallation(Repo, TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(SignatureStatus.Unsigned, TrustedKey);

        PluginManagementService.IsVerified(installation, Trusted(TrustedKey)).Should().BeFalse();
    }

    [Fact]
    public void A_row_carrying_a_key_under_a_failing_verdict_is_not_verified()
    {
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var installation = new PluginInstallation(Repo, TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(installation);
        db.Entry(installation).Property(i => i.SignatureStatus).CurrentValue = SignatureStatus.VerificationFailed;
        db.Entry(installation).Property(i => i.VerifyingPublicKeyMlDsa65).CurrentValue = TrustedKey;
        db.SaveChanges();

        PluginManagementService.IsVerified(db.PluginInstallations.Single(), Trusted(TrustedKey))
            .Should().BeFalse("a key on a failed verification verified nothing");
    }

    [Fact]
    public void A_first_party_plugin_verified_by_the_built_in_official_key_earns_the_badge_with_nothing_configured()
    {
        var row = Verified(TypeId, SeedIds.OfficialPublisherPublicKeyMlDsa65, DateTimeOffset.UnixEpoch);

        PluginManagementService.IsVerified(row, PluginManagementService.BadgeKeys([])).Should().BeTrue();
    }

    [Fact]
    public void The_built_in_key_does_not_extend_the_badge_to_another_publisher()
    {
        var row = Verified(TypeId, ForeignKey, DateTimeOffset.UnixEpoch);

        PluginManagementService.IsVerified(row, PluginManagementService.BadgeKeys([TrustedKey])).Should().BeFalse();
    }

    [Fact]
    public void A_padded_trusted_key_still_matches_the_recorded_one()
    {
        var row = Verified(TypeId, "  " + TrustedKey + "  ", DateTimeOffset.UnixEpoch);

        PluginManagementService.IsVerified(row, Trusted(TrustedKey)).Should().BeTrue();
    }
}
