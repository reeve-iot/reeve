using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class OfficialPublisherKeyTests
{
    private const string Manifest = "{\"pluginTypeId\":\"p\",\"version\":\"1.0.0\"}";

    private static readonly string FirstPartyRelease =
        Path.Combine(AppContext.BaseDirectory, "Plugins", "fixtures", "official-release", "Reeve.Plugins.Nut.dll");

    private static TrustedSigningKey[] KeysTheModelSeeds()
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);
        return db.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(TrustedSigningKey))!
            .GetSeedData()
            .Select(row => new TrustedSigningKey(
                (Guid)row[nameof(TrustedSigningKey.Id)]!,
                (string)row[nameof(TrustedSigningKey.PublicKeyMlDsa65)]!,
                (string?)row[nameof(TrustedSigningKey.SignedByIdentifier)],
                (Guid)row[nameof(TrustedSigningKey.TrustedByUserId)]!,
                (DateTimeOffset)row[nameof(TrustedSigningKey.TrustedAtUtc)]!,
                (string?)row[nameof(TrustedSigningKey.Note)]))
            .ToArray();
    }

    private static SigningKeyCandidate[] CandidatesFor(TrustedKeysConfig trusted) =>
        PluginSigningKeyResolver.Resolve(null, null, trusted).ToArray();

    private static SignatureVerificationResult ResultOfFirstPartyRelease(TrustedKeysConfig trusted, string? signature, string? signedBy = "reeve") =>
        PluginSignatureVerifier.Verify(FirstPartyRelease, Manifest, signature, signedBy, CandidatesFor(trusted));

    private static SignatureStatus StatusOfFirstPartyRelease(TrustedKeysConfig trusted, string? signature, string? signedBy = "reeve") =>
        ResultOfFirstPartyRelease(trusted, signature, signedBy).Status;

    private static string SignFirstPartyRelease(MlDsaTestKey signer) => signer.SignSingleFile(Manifest, FirstPartyRelease);

    private static TrustedKeysConfig SeededWithOfficialLabelKey(MlDsaTestKey extra)
    {
        var seeded = KeysTheModelSeeds().ToList();
        seeded.Add(new TrustedSigningKey(
            Guid.NewGuid(), extra.PublicKeyBase64, SeedIds.OfficialPublisherSignedBy, Guid.NewGuid(), DateTimeOffset.UnixEpoch, null));
        return TrustedKeysConfigLoader.Build(seeded);
    }

    [Fact]
    public void A_first_party_release_verifies_against_a_key_trusted_under_the_official_label_next_to_the_seeded_key()
    {
        using var signer = new MlDsaTestKey();
        var trusted = SeededWithOfficialLabelKey(signer);

        StatusOfFirstPartyRelease(trusted, SignFirstPartyRelease(signer)).Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void An_unsigned_release_from_the_official_source_is_not_verified()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        StatusOfFirstPartyRelease(trusted, signature: null).Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_release_from_the_official_source_signed_by_another_key_is_not_verified_because_the_seeded_key_is_a_usable_ml_dsa_key()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());
        using var other = new MlDsaTestKey();

        var result = ResultOfFirstPartyRelease(trusted, SignFirstPartyRelease(other));

        result.Status.Should().Be(SignatureStatus.VerificationFailed);
        result.Reason.Should().Be("signature_invalid");
    }

    [Fact]
    public void A_release_claiming_another_signer_is_not_offered_the_official_key()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        using var signer = new MlDsaTestKey();
        var withLabelledKey = SeededWithOfficialLabelKey(signer);

        StatusOfFirstPartyRelease(withLabelledKey, SignFirstPartyRelease(signer), signedBy: "someone-else")
            .Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_revoked_built_in_key_verifies_nothing_and_is_reported_as_revoked()
    {
        using var signer = new MlDsaTestKey();
        var builtIn = KeysTheModelSeeds().Single();
        builtIn.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var labelled = new TrustedSigningKey(
            Guid.NewGuid(), signer.PublicKeyBase64, SeedIds.OfficialPublisherSignedBy, Guid.NewGuid(), DateTimeOffset.UnixEpoch, null);
        labelled.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var trusted = TrustedKeysConfigLoader.Build([builtIn, labelled]);

        trusted.Revoked.Should().Contain(SeedIds.OfficialPublisherPublicKeyMlDsa65);
        StatusOfFirstPartyRelease(trusted, SignFirstPartyRelease(signer)).Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_managed_key_list_that_declares_the_official_key_verifies_first_party_releases()
    {
        using var signer = new MlDsaTestKey();
        var declared = ManagedTrustedKeys.Build(new ManagedTrustedKeysOptions
        {
            Trusted = [new ManagedTrustedKeyOptions { Key = signer.PublicKeyBase64, Signer = SeedIds.OfficialPublisherSignedBy }],
        });

        StatusOfFirstPartyRelease(declared, SignFirstPartyRelease(signer)).Should().Be(SignatureStatus.Verified);
    }
}
