using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class BootstrapPasswordChangeCookieTests
{
    private const string VerifyUrl = "http://localhost/api/auth/2fa/webauthn/verify-assertion";

    [Fact]
    public void The_rotation_cookie_is_replayed_to_change_bootstrap_password()
    {
        var container = new CookieContainer();
        container.SetCookies(new Uri(VerifyUrl), IssuedCookie());

        var replayed = container.GetCookieHeader(new Uri("http://localhost/api/auth/change-bootstrap-password"));

        replayed.Should().Contain("reeve_bootstrap=",
            "the token is useless unless the client replays it to its only consumer");
    }

    [Fact]
    public void The_rotation_cookie_is_not_replayed_outside_the_auth_routes()
    {
        var container = new CookieContainer();
        container.SetCookies(new Uri(VerifyUrl), IssuedCookie());

        var replayed = container.GetCookieHeader(new Uri("http://localhost/api/devices"));

        replayed.Should().NotContain("reeve_bootstrap",
            "a rotation token is not an ambient credential — it must not ride along on ordinary API calls");
    }

    [Fact]
    public void The_rotation_cookie_carries_a_ten_minute_budget_and_is_not_script_readable()
    {
        var cookie = IssuedCookie();

        cookie.Should().Contain("max-age=600", "the cookie must not outlive the token's own JWT lifetime");
        cookie.Should().Contain("httponly");
        cookie.Should().Contain("samesite=strict");
        cookie.Should().Contain("path=/api/auth");
    }

    private static string IssuedCookie()
    {
        var userId = Guid.NewGuid();
        var webAuthnService = Substitute.For<IWebAuthnService>();
        var authService = Substitute.For<IAuthService>();

        webAuthnService.VerifyAssertionAsync("challenge-token", null, "{}", Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(userId, "password"));
        authService.IssuePasswordRotationTokenAsync(userId, Arg.Any<CancellationToken>())
            .Returns("a-real-rotation-token");

        var controller = new WebAuthnController(
            webAuthnService,
            Substitute.For<IStepUpService>(),
            authService,
            Substitute.For<ISignInMethodReader>(),
            Substitute.For<ISessionStore>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        controller.VerifyAssertion(
            new WebAuthnVerifyAssertionRequest("challenge-token", "{}"), CancellationToken.None)
            .GetAwaiter().GetResult();

        return controller.Response.Headers.SetCookie
            .Single(cookie => cookie!.StartsWith("reeve_bootstrap=", StringComparison.Ordinal))!;
    }
}
