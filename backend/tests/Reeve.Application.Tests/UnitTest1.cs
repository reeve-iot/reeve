using AwesomeAssertions;
using Reeve.Application.Authentication;

namespace Reeve.Application.Tests;

public sealed class AuthenticationExceptionTests
{
    [Fact]
    public void Authentication_exceptions_expose_expected_messages()
    {
        new InvalidCredentialsException().Message.Should().Be("The supplied credentials are invalid.");
        new InvalidBootstrapPasswordChangeTokenException().Message.Should().Be("The bootstrap password change token is invalid or expired.");
        new BootstrapPasswordChangeNotRequiredException().Message.Should().Be("The account does not require a bootstrap password change.");
        new InvalidRefreshTokenException().Message.Should().Be("The refresh token is invalid or expired.");
    }
}
