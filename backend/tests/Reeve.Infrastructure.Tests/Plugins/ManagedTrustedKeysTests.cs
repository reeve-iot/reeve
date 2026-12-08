using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ManagedTrustedKeysTests
{
    private static readonly string KeyA = FillerKey.Of(1);
    private static readonly string KeyB = FillerKey.Of(2);
    private static readonly string KeyC = FillerKey.Of(0);
    private static readonly string KeyD = Convert.ToBase64String(new byte[1952].Select((_, i) => i == 0 ? (byte)0xFF : (byte)0).ToArray());

    private static ManagedTrustedKeyOptions Trusted(string? key, string? signer = null, string? note = null) =>
        new() { Key = key, Signer = signer, Note = note };

    private static ManagedRevokedKeyOptions Revoked(string? key) => new() { Key = key };

    private static ManagedTrustedKeysOptions Options(ManagedTrustedKeyOptions[] trusted, params ManagedRevokedKeyOptions[] revoked) =>
        new() { Trusted = [.. trusted], Revoked = [.. revoked] };

    [Fact]
    public void A_well_formed_declaration_passes_and_trims_what_it_builds()
    {
        var options = Options([Trusted($" {KeyA} ", " reeve ", " confirmed "), Trusted(KeyB)], Revoked(KeyC));

        ManagedTrustedKeys.Validate(options).Should().BeEmpty();
        var config = ManagedTrustedKeys.Build(options);

        config.Trusted.Should().Equal(new TrustedKeyEntry(KeyA, "reeve", "confirmed"), new TrustedKeyEntry(KeyB, null, null));
        config.Revoked.Should().Equal(KeyC);
    }

    [Theory]
    [InlineData("too-short")]
    [InlineData("!!!! not base64 at all !!")]
    [InlineData("AAAA")]
    public void A_malformed_key_is_refused_by_name_and_the_reason_never_carries_the_value(string key)
    {
        var problems = ManagedTrustedKeys.Validate(Options([Trusted(KeyA), Trusted(key)], Revoked(key)));

        problems.Should().HaveCount(2);
        problems[0].Should().StartWith("Trusted:1:Key");
        problems[1].Should().StartWith("Revoked:0:Key");
        problems.Should().NotBeEmpty().And.OnlyContain(problem => !problem.Contains(key));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void A_missing_key_is_refused_by_name(string? key)
    {
        ManagedTrustedKeys.Validate(Options([Trusted(key)])).Should().ContainSingle().Which.Should().Be("Trusted:0:Key is required");
    }

    [Fact]
    public void A_key_listed_twice_is_refused_by_the_positions_of_both_and_never_by_value()
    {
        var problems = ManagedTrustedKeys.Validate(Options([Trusted(KeyA), Trusted(KeyB), Trusted($" {KeyA}")], Revoked(KeyC), Revoked(KeyC)));

        problems.Should().Equal("Trusted:2:Key repeats Trusted:0:Key", "Revoked:1:Key repeats Revoked:0:Key");
    }

    [Fact]
    public void A_key_that_is_both_trusted_and_revoked_is_refused()
    {
        var problems = ManagedTrustedKeys.Validate(Options([Trusted(KeyA), Trusted(KeyB)], Revoked(KeyB)));

        problems.Should().ContainSingle().Which.Should().Be("Revoked:0:Key is also listed in Trusted:1:Key");
    }

    [Fact]
    public void A_signer_or_note_the_api_would_refuse_is_refused()
    {
        var problems = ManagedTrustedKeys.Validate(Options([
            Trusted(KeyA, new string('s', ManagedTrustedKeys.MaxSignerLength + 1)),
            Trusted(KeyB, "line\nbreak", new string('n', ManagedTrustedKeys.MaxNoteLength + 1))]));

        problems.Should().Equal(
            "Trusted:0:Signer is longer than 200 characters",
            "Trusted:1:Signer contains control characters",
            "Trusted:1:Note is longer than 500 characters");
    }

    [Fact]
    public void The_digest_follows_the_effective_list_and_not_its_order_or_its_notes()
    {
        var first = new TrustedKeysConfig([new(KeyA, "reeve", "one"), new(KeyB, null, null)], [KeyC]);
        var reordered = new TrustedKeysConfig([new(KeyB, null, "other"), new(KeyA, "reeve", null)], [KeyC, KeyC]);
        var withoutB = new TrustedKeysConfig([new(KeyA, "reeve", "one")], [KeyC]);
        var revokedB = new TrustedKeysConfig([new(KeyA, "reeve", "one")], [KeyC, KeyB]);
        var otherSigner = new TrustedKeysConfig([new(KeyA, "someone", "one"), new(KeyB, null, null)], [KeyC]);

        ManagedTrustedKeys.Digest(reordered).Should().Be(ManagedTrustedKeys.Digest(first));
        new[] { withoutB, revokedB, otherSigner }.Select(ManagedTrustedKeys.Digest)
            .Append(ManagedTrustedKeys.Digest(first)).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void The_listing_marks_every_declared_key_as_config_and_invents_no_user_or_time()
    {
        var listing = ManagedTrustedKeys.ToListing(new TrustedKeysConfig([new(KeyA, "reeve", "note")], [KeyC]));

        listing.Should().HaveCount(2);
        listing.Should().NotBeEmpty().And.OnlyContain(key => key.Source == "config" && key.TrustedByUserId == null && key.TrustedAtUtc == null
            && key.RevokedAtUtc == null && key.RevokedByUserId == null);
        listing.Select(key => key.IsActive).Should().Equal(true, false);
        listing.Select(key => key.PublicKeyMlDsa65).Should().Equal(KeyA, KeyC);
    }

    [Fact]
    public void A_signer_and_a_note_of_exactly_the_longest_allowed_length_are_accepted()
    {
        ManagedTrustedKeys.Validate(Options([
            Trusted(KeyA, new string('s', ManagedTrustedKeys.MaxSignerLength), new string('n', ManagedTrustedKeys.MaxNoteLength))]))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_change_of_the_declared_list_is_logged_under_the_feature_with_its_counts()
    {
        var recorder = new TrustedKeysLogRecorder();
        using var services = new ServiceCollection().AddLogging(b => b.AddProvider(recorder)).BuildServiceProvider();

        ManagedTrustedKeys.Binding.Changed(services)(new TrustedKeysConfig([new(KeyA, "reeve", null)], [KeyC, KeyB]));

        var entry = recorder.Entries.Should().ContainSingle().Subject;
        entry.Category.Should().EndWith(Reeve.Application.Configuration.FeatureKeys.TrustedKeys);
        entry.Level.Should().Be(LogLevel.Information);
        entry.Values["TrustedCount"].Should().Be(1);
        entry.Values["RevokedCount"].Should().Be(2);
    }

    [Fact]
    public void The_digest_of_a_fixed_list_is_the_value_replicas_of_every_build_store_and_compare()
    {
        var config = new TrustedKeysConfig([new(KeyA, "reeve", "note"), new(KeyB, null, null)], [KeyC, KeyD]);

        ManagedTrustedKeys.Digest(config).Should().Be("x/VlvtyWbwOjeBkNe7/7EuY83jiDsmas5Ex/6n1B2kw=");
    }
}
