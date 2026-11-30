using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WebAuthnVerifyAssertionRotationTests
{
    private static readonly Guid UserId = Guid.Parse("6d0a2f61-9d3e-4a6c-8f0e-3e6f2b1c4d55");

    private readonly IWebAuthnService webAuthnService = Substitute.For<IWebAuthnService>();
    private readonly IAuthService authService = Substitute.For<IAuthService>();
    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();

    [Fact]
    public async Task A_proven_assertion_by_a_user_who_owes_a_password_rotation_issues_no_session()
    {
        var controller = CreateController(rotationToken: "a-real-rotation-token");

        var result = await controller.VerifyAssertion(
            new WebAuthnVerifyAssertionRequest("challenge-token", "{}"), CancellationToken.None);

        var payload = OkPayload(result);
        payload.RequiresPasswordChange.Should().BeTrue(
            "the account still carries MustChangePassword, and the response must not claim otherwise");
        payload.User.Should().BeNull(
            "the login route withholds the user payload until the rotation is done; this route must agree");

        await sessionStore.DidNotReceiveWithAnyArgs().CreateSessionAsync(default, default!);
        SetCookies(controller).Should().NotContain(
            cookie => cookie.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "a proven second factor must not buy a full session that the password alone would not have bought");
        SetCookies(controller).Should().Contain(
            cookie => cookie.StartsWith("reeve_bootstrap=", StringComparison.Ordinal),
            "the caller must still be handed the scoped rotation token, as the login route does");
    }

    [Fact]
    public async Task A_proven_assertion_by_a_user_who_owes_nothing_still_issues_a_session()
    {
        var controller = CreateController(rotationToken: null);

        var result = await controller.VerifyAssertion(
            new WebAuthnVerifyAssertionRequest("challenge-token", "{}"), CancellationToken.None);

        var payload = OkPayload(result);
        payload.RequiresPasswordChange.Should().BeFalse();
        payload.User.Should().NotBeNull();
        SetCookies(controller).Should().Contain(
            cookie => cookie.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal));
    }

    private WebAuthnController CreateController(string? rotationToken)
    {
        webAuthnService
            .VerifyAssertionAsync("challenge-token", null, "{}", Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(UserId, "password"));
        authService
            .IssuePasswordRotationTokenAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(rotationToken);
        authService
            .GetCurrentUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new CurrentUserResponse(UserId, "rotator", "Rotator", null, rotationToken is not null, [], []));
        sessionStore
            .CreateSessionAsync(UserId, Arg.Any<CurrentUserResponse>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns("session-id");

        return new WebAuthnController(
            webAuthnService,
            Substitute.For<IStepUpService>(),
            authService,
            Substitute.For<ISignInMethodReader>(),
            sessionStore)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static LoginClientResponse OkPayload(ActionResult<LoginClientResponse> result)
        => result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<LoginClientResponse>().Subject;

    private static IReadOnlyList<string> SetCookies(ControllerBase controller)
        => controller.Response.Headers.SetCookie.ToArray()!;
}
