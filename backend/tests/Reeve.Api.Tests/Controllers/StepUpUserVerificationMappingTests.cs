using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Controllers;

public sealed class StepUpUserVerificationMappingTests
{
    private static readonly Guid UserId = Guid.Parse("d4d4d4d4-4444-4444-8444-444444444444");

    private static readonly WebAuthnVerifyAssertionRequest Request =
        new("challenge-token", "{\"id\":\"assertion\"}") { BindingVerifier = "verifier" };

    [Fact]
    public async Task An_unverified_authenticator_is_answered_400_user_verification_required()
    {
        var stepUpService = Substitute.For<IStepUpService>();
        stepUpService
            .VerifyWebAuthnAsync(UserId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WebAuthnVerificationException(WebAuthnVerificationException.UserVerificationRequiredReason));

        var result = await CreateController(stepUpService).VerifyAssertion(Request, CancellationToken.None);

        var badRequest = result.Result.Should().BeOfType<BadRequestObjectResult>(
            "a locked device is a badly-performed CEREMONY, not a verdict on the credential or the session — and a " +
            "401 here is one forgotten `credentialRecheck` flag away from signing the user out because their phone " +
            "was locked").Subject;

        var problem = badRequest.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status400BadRequest);

        problem.Detail.Should().Be("user_verification_required",
            "this exact string is what the web and mobile clients switch on to render \"Your device didn't check " +
            "it was you\"; anything else reaches the user as the generic copy");
    }

    [Fact]
    public async Task Every_other_failure_is_still_the_indistinguishable_401_expired_challenge()
    {
        var stepUpService = Substitute.For<IStepUpService>();
        stepUpService
            .VerifyWebAuthnAsync(UserId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);

        var result = await CreateController(stepUpService).VerifyAssertion(Request, CancellationToken.None);

        var unauthorized = result.Result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        var problem = unauthorized.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status401Unauthorized);
        problem.Detail.Should().Be("expired_challenge");
    }

    private static StepUpController CreateController(IStepUpService stepUpService)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 8, 14, 12, 0, 0, TimeSpan.Zero));

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
        };

        return new StepUpController(stepUpService, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
