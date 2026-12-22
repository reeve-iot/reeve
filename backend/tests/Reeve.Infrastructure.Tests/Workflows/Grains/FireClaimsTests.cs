using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class FireClaimsTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider time = new();
    private readonly FireClaims claims;

    public FireClaimsTests() => claims = new FireClaims(time);

    [Fact]
    public void A_held_key_is_refused_until_its_window_has_passed()
    {
        claims.TryClaim("key", Window, null).Should().BeTrue();
        time.Advance(Window - TimeSpan.FromSeconds(1));
        claims.TryClaim("key", Window, null).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        claims.TryClaim("key", Window, null).Should().BeTrue();
    }

    [Fact]
    public void Another_key_is_free_while_one_is_held()
    {
        claims.TryClaim("key", Window, null);

        claims.TryClaim("other", Window, null).Should().BeTrue();
    }

    [Fact]
    public void The_holder_claims_again_and_renews_the_window()
    {
        claims.TryClaim("key", Window, "replica-a").Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(20));
        claims.TryClaim("key", Window, "replica-a").Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(20));

        claims.TryClaim("key", Window, "replica-b").Should().BeFalse();
    }

    [Theory]
    [InlineData("replica-b")]
    [InlineData(null)]
    public void A_key_held_by_a_holder_is_refused_to_anyone_else(string? other)
    {
        claims.TryClaim("key", Window, "replica-a");

        claims.TryClaim("key", Window, other).Should().BeFalse();
    }

    [Fact]
    public void A_key_claimed_without_a_holder_is_refused_to_a_holder()
    {
        claims.TryClaim("key", Window, null);

        claims.TryClaim("key", Window, "replica-a").Should().BeFalse();
    }

    [Theory]
    [InlineData("", 30)]
    [InlineData("key", 0)]
    [InlineData("key", -1)]
    public void An_empty_key_or_a_window_that_is_not_positive_claims_nothing(string key, int seconds)
    {
        claims.TryClaim(key, TimeSpan.FromSeconds(seconds), null).Should().BeTrue();
        claims.TryClaim(key, TimeSpan.FromSeconds(seconds), null).Should().BeTrue();
    }
}
