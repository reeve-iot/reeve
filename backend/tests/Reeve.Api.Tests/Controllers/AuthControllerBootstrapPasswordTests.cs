using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Managed;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class AuthControllerBootstrapPasswordTests
{
    private const string BootstrapToken = "bootstrap-token";
    private static readonly ChangeBootstrapPasswordRequest Request = new("current", "Pa55!word-new");
    private readonly IAuthService authService = Substitute.For<IAuthService>();

    private AuthController Controller(string? bootstrapCookie)
    {
        var httpContext = new DefaultHttpContext();
        if (bootstrapCookie is not null)
        {
            httpContext.Request.Headers.Cookie = $"reeve_bootstrap={bootstrapCookie}";
        }

        return new AuthController(
            authService, Substitute.For<ISessionStore>(), Substitute.For<IAuditWriter>(), Substitute.For<ISafeModeState>(),
            Substitute.For<IOidcHandoffStore>(), DeploymentCapabilities.All)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task A_missing_password_change_token_answers_the_detail_that_ends_the_session()
    {
        var result = await Controller(bootstrapCookie: null).ChangeBootstrapPassword(Request, CancellationToken.None);

        Detail(result).Should().Be("Unauthenticated");
    }

    [Fact]
    public async Task An_expired_password_change_token_answers_the_detail_that_ends_the_session()
    {
        authService.ChangeBootstrapPasswordAsync(BootstrapToken, Request.CurrentPassword, Request.NewPassword, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidBootstrapPasswordChangeTokenException());

        var result = await Controller(BootstrapToken).ChangeBootstrapPassword(Request, CancellationToken.None);

        Detail(result).Should().Be("Unauthenticated");
    }

    [Fact]
    public async Task A_wrong_current_password_answers_a_detail_that_keeps_the_session()
    {
        authService.ChangeBootstrapPasswordAsync(BootstrapToken, Request.CurrentPassword, Request.NewPassword, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidCredentialsException());

        var result = await Controller(BootstrapToken).ChangeBootstrapPassword(Request, CancellationToken.None);

        Detail(result).Should().Be("Invalid credentials");
    }

    private static string? Detail(ActionResult<CurrentUserResponse> result)
    {
        var unauthorized = result.Result.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        return unauthorized.Value.Should().BeOfType<ProblemDetails>().Subject.Detail;
    }
}
