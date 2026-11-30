using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcEmailVerifiedClaimTests
{
    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData(" true ")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("YES")]
    public void ParseEmailVerified_accepts_the_shapes_providers_actually_emit(string claimValue)
    {
        OidcBackchannelClient.ParseEmailVerified(claimValue).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("maybe")]
    public void ParseEmailVerified_treats_anything_else_as_unverified(string? claimValue)
    {
        OidcBackchannelClient.ParseEmailVerified(claimValue).Should().BeFalse();
    }
}
