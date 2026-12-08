using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class TrustedSigningKeyTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)3, 1952).ToArray());
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    private static TrustedSigningKey Trusted(string? key = null, string? signedBy = "reeve")
        => new(Guid.NewGuid(), key ?? Key, signedBy, Actor, At, note: null);

    [Fact]
    public void Records_who_trusted_the_key_and_when()
    {
        var k = Trusted();

        k.PublicKeyMlDsa65.Should().Be(Key);
        k.SignedByIdentifier.Should().Be("reeve");
        k.TrustedByUserId.Should().Be(Actor);
        k.TrustedAtUtc.Should().Be(At);
        k.IsActive.Should().BeTrue();
        k.RevokedAtUtc.Should().BeNull();
    }

    [Fact]
    public void A_revoked_key_stops_being_active_but_keeps_its_history()
    {
        var k = Trusted();
        var revoker = Guid.NewGuid();

        k.Revoke(revoker, At.AddDays(1));

        k.IsActive.Should().BeFalse();
        k.RevokedByUserId.Should().Be(revoker);
        k.RevokedAtUtc.Should().Be(At.AddDays(1));
        k.TrustedByUserId.Should().Be(Actor, "revoking must not erase who admitted the key");
        k.TrustedAtUtc.Should().Be(At);
        k.PublicKeyMlDsa65.Should().Be(Key, "the key itself is the evidence — it must survive revocation");
    }

    [Fact]
    public void Revoking_twice_keeps_the_first_revocation()
    {
        var k = Trusted();
        var first = Guid.NewGuid();
        k.Revoke(first, At.AddDays(1));

        k.Revoke(Guid.NewGuid(), At.AddDays(2));

        k.RevokedByUserId.Should().Be(first, "the first revocation is the one that took effect");
        k.RevokedAtUtc.Should().Be(At.AddDays(1));
    }

    [Fact]
    public void A_revoked_key_can_be_trusted_again_as_a_deliberate_act()
    {
        var k = Trusted();
        k.Revoke(Guid.NewGuid(), At.AddDays(1));
        var reinstater = Guid.NewGuid();

        k.Reinstate(reinstater, At.AddDays(2));

        k.IsActive.Should().BeTrue();
        k.RevokedAtUtc.Should().BeNull();
        k.TrustedByUserId.Should().Be(reinstater, "the person putting it back is the one now accountable");
        k.TrustedAtUtc.Should().Be(At.AddDays(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 at all!!")]
    [InlineData("c2hvcnQ=")]
    public void A_value_that_cannot_be_an_ml_dsa_65_key_is_refused(string? bad)
    {
        var act = () => new TrustedSigningKey(Guid.NewGuid(), bad!, "reeve", Actor, At, null);

        act.Should().Throw<ArgumentException>(
            "a malformed key in the trust list would silently verify nothing while looking configured");
    }

    [Fact]
    public void The_key_is_trimmed_so_a_pasted_value_matches_the_one_from_an_index()
    {
        var k = Trusted($"  {Key}\n");

        k.PublicKeyMlDsa65.Should().Be(Key);
    }

    [Fact]
    public void An_empty_signed_by_label_is_normalized_to_null()
    {
        Trusted(signedBy: "   ").SignedByIdentifier.Should().BeNull();
    }
}
