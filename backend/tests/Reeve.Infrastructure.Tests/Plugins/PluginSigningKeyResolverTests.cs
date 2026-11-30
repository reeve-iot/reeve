using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSigningKeyResolverTests
{
    private const string RepoKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string TrustedA = "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=";
    private const string TrustedB = "MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI=";

    private static TrustedSigningKey Key(string k, string? signedBy = "reeve", bool revoked = false)
    {
        var key = new TrustedSigningKey(Guid.NewGuid(), k, signedBy, Guid.NewGuid(), DateTimeOffset.UnixEpoch, null);
        if (revoked) key.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(1));
        return key;
    }

    private static TrustedKeysConfig Config(params TrustedSigningKey[] rows) => TrustedKeysConfigLoader.Build(rows);

    [Fact]
    public void With_nothing_configured_there_are_no_candidates()
    {
        PluginSigningKeyResolver.Resolve(null, null, TrustedKeysConfig.Empty).Should().BeEmpty(
            "no key means verification is impossible — the caller must record Unsigned, not guess");
    }

    [Fact]
    public void A_repository_key_is_a_candidate_on_its_own()
    {
        var c = PluginSigningKeyResolver.Resolve(RepoKey, "operator", TrustedKeysConfig.Empty);

        c.Should().ContainSingle();
        c[0].PublicKeyEd25519.Should().Be(RepoKey);
        c[0].SignedByIdentifier.Should().Be("operator");
    }

    [Fact]
    public void Active_trusted_keys_are_candidates_for_every_repository()
    {
        var c = PluginSigningKeyResolver.Resolve(null, null, Config(Key(TrustedA), Key(TrustedB)));

        c.Select(x => x.PublicKeyEd25519).Should().BeEquivalentTo([TrustedA, TrustedB]);
    }

    [Fact]
    public void The_repository_key_replaces_the_trusted_list_rather_than_heading_it()
    {
        var c = PluginSigningKeyResolver.Resolve(RepoKey, "operator", Config(Key(TrustedA)));

        c.Select(x => x.PublicKeyEd25519).Should().Equal([RepoKey],
            "an explicit per-repository pin is an override, so nothing else may verify that repository");
    }

    [Fact]
    public void A_revoked_key_is_not_a_candidate()
    {
        var c = PluginSigningKeyResolver.Resolve(null, null, Config(Key(TrustedA, revoked: true), Key(TrustedB)));

        c.Select(x => x.PublicKeyEd25519).Should().BeEquivalentTo([TrustedB],
            "revocation must actually withdraw verification power, not merely annotate the row");
    }

    [Fact]
    public void Revoking_every_key_leaves_nothing_to_verify_with()
    {
        PluginSigningKeyResolver.Resolve(null, null, Config(Key(TrustedA, revoked: true))).Should().BeEmpty();
    }

    [Fact]
    public void A_trusted_key_duplicating_the_repository_key_is_not_offered_twice()
    {
        var c = PluginSigningKeyResolver.Resolve(RepoKey, "operator", Config(Key(RepoKey, "reeve")));

        c.Should().ContainSingle("the same key twice is wasted verification work and a confusing audit trail");
        c[0].SignedByIdentifier.Should().Be("operator", "the repository's own label wins for its own key");
    }

    [Fact]
    public void Candidate_order_does_not_depend_on_how_the_rows_were_fetched()
    {
        var older = Key(TrustedA);
        var newer = Key(TrustedB);
        typeof(TrustedSigningKey).GetProperty(nameof(TrustedSigningKey.TrustedAtUtc))!
            .SetValue(newer, DateTimeOffset.UnixEpoch.AddHours(1));

        var oneWay = PluginSigningKeyResolver.Resolve(null, null, Config(newer, older));
        var theOther = PluginSigningKeyResolver.Resolve(null, null, Config(older, newer));

        oneWay.Select(x => x.PublicKeyEd25519).Should().Equal(theOther.Select(x => x.PublicKeyEd25519));
        oneWay.Select(x => x.PublicKeyEd25519).Should().Equal([TrustedA, TrustedB],
            "trusted keys are offered oldest-trust-first regardless of fetch order");
    }

    [Fact]
    public void A_repository_key_without_a_label_is_a_candidate_with_no_label()
    {
        var c = PluginSigningKeyResolver.Resolve(RepoKey, null, TrustedKeysConfig.Empty);

        c.Should().ContainSingle().Which.SignedByIdentifier.Should().BeNull();
        PluginSigningKeyResolver.Resolve(RepoKey, "   ", TrustedKeysConfig.Empty).Single().SignedByIdentifier.Should().BeNull();
    }

    [Fact]
    public void A_repository_key_and_label_are_trimmed()
    {
        var c = PluginSigningKeyResolver.Resolve($"  {RepoKey} ", "  operator ", TrustedKeysConfig.Empty);

        c.Should().ContainSingle().Which.Should().Be(new SigningKeyCandidate(RepoKey, "operator", Pinned: true));
    }

    [Fact]
    public void A_key_listed_twice_in_the_trusted_list_is_offered_once_with_its_first_label()
    {
        var trusted = new TrustedKeysConfig([new(TrustedA, "first", null), new(TrustedB, null, null), new(TrustedA, "second", null)], []);

        var c = PluginSigningKeyResolver.Resolve(null, null, trusted);

        c.Should().Equal(new SigningKeyCandidate(TrustedA, "first"), new SigningKeyCandidate(TrustedB, null));
    }
}
