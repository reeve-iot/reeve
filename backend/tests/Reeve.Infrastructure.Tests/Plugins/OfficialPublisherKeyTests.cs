using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using NSec.Cryptography;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class OfficialPublisherKeyTests
{
    private const string FirstPartySignature =
        "c7aQJvboIXXMfEGt4FA8bkVr7dR9zd15Ob8UQu21OU0DmKl/T/5c/lDVqcu2MozIcda3WwgXgNQcaBBxZFFUAA==";

    private static readonly string FirstPartyRelease =
        Path.Combine(AppContext.BaseDirectory, "Plugins", "fixtures", "official-release", "Reeve.Plugins.Nut.dll");

    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    private static TrustedSigningKey[] KeysTheModelSeeds()
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused.invalid").Options);
        return db.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(TrustedSigningKey))!
            .GetSeedData()
            .Select(row => new TrustedSigningKey(
                (Guid)row[nameof(TrustedSigningKey.Id)]!,
                (string)row[nameof(TrustedSigningKey.PublicKeyEd25519)]!,
                (string?)row[nameof(TrustedSigningKey.SignedByIdentifier)],
                (Guid)row[nameof(TrustedSigningKey.TrustedByUserId)]!,
                (DateTimeOffset)row[nameof(TrustedSigningKey.TrustedAtUtc)]!,
                (string?)row[nameof(TrustedSigningKey.Note)]))
            .ToArray();
    }

    private static SignatureStatus StatusOfFirstPartyRelease(TrustedKeysConfig trusted, string? signature, string? signedBy = "reeve") =>
        PluginSignatureVerifier.Verify(
            FirstPartyRelease, signature, signedBy, PluginSigningKeyResolver.Resolve(null, null, trusted)).Status;

    private static string SignWithAnotherKey()
    {
        using var other = Key.Create(Ed25519);
        var payload = Encoding.UTF8.GetBytes(
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FirstPartyRelease))).ToLowerInvariant());
        return Convert.ToBase64String(Ed25519.Sign(other, payload));
    }

    [Fact]
    public void A_first_party_release_verifies_against_the_key_a_fresh_model_trusts_with_no_operator_action()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        StatusOfFirstPartyRelease(trusted, FirstPartySignature).Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void An_unsigned_release_from_the_official_source_is_not_verified()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        StatusOfFirstPartyRelease(trusted, signature: null).Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_release_from_the_official_source_signed_by_another_key_is_not_verified()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        StatusOfFirstPartyRelease(trusted, SignWithAnotherKey()).Should().Be(SignatureStatus.VerificationFailed);
    }

    [Fact]
    public void A_release_claiming_another_signer_is_not_offered_the_official_key()
    {
        var trusted = TrustedKeysConfigLoader.Build(KeysTheModelSeeds());

        StatusOfFirstPartyRelease(trusted, FirstPartySignature, signedBy: "someone-else")
            .Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_revoked_built_in_key_verifies_nothing_and_is_reported_as_revoked()
    {
        var builtIn = KeysTheModelSeeds().Single();
        builtIn.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var trusted = TrustedKeysConfigLoader.Build([builtIn]);

        trusted.Revoked.Should().Equal(SeedIds.OfficialPublisherPublicKeyEd25519);
        StatusOfFirstPartyRelease(trusted, FirstPartySignature).Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_managed_key_list_that_declares_the_official_key_verifies_first_party_releases()
    {
        var declared = ManagedTrustedKeys.Build(new ManagedTrustedKeysOptions
        {
            Trusted = [new ManagedTrustedKeyOptions { Key = SeedIds.OfficialPublisherPublicKeyEd25519, Signer = SeedIds.OfficialPublisherSignedBy }],
        });

        StatusOfFirstPartyRelease(declared, FirstPartySignature).Should().Be(SignatureStatus.Verified);
    }
}
