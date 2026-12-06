using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class FederatedSecondFactorSessionTests
{
    private static readonly Guid UserId = Guid.Parse("0b7c2a55-3c1d-4e8f-9a6b-1d2e3f4a5b6c");
    private static readonly FederatedSessionLink Link = new(
        Guid.Parse("5f1e2d3c-4b5a-4968-8776-655443322110"), "idp-refresh-token", DateTimeOffset.Parse("2026-11-20T12:00:00Z"));

    private readonly IAuthService authService = Substitute.For<IAuthService>();
    private readonly ISessionStore sessionStore = Substitute.For<ISessionStore>();

    public FederatedSecondFactorSessionTests()
    {
        authService.IssuePasswordRotationTokenAsync(UserId, Arg.Any<CancellationToken>()).Returns((string?)null);
        authService.GetCurrentUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new CurrentUserResponse(UserId, "federated", "Federated", null, false, [], []));
        sessionStore.CreateSessionAsync(default, default!, default, default, default, default).ReturnsForAnyArgs("session-id");
    }

    public static TheoryData<FederatedSessionLink?> Links => [Link, null!];

    [Theory]
    [MemberData(nameof(Links))]
    public async Task A_totp_sign_in_opens_the_session_with_the_provider_link_its_challenge_carried(FederatedSessionLink? link)
    {
        var totpService = Substitute.For<ITotpService>();
        totpService.VerifyForLoginAsync("challenge-token", null, "123456", null, Arg.Any<CancellationToken>())
            .Returns(new TotpVerifyResponse(UserId.ToString(), link is null ? "password" : "oidc") { Federation = link });
        var controller = new TwoFactorController(
            totpService, authService, sessionStore, Substitute.For<ITotpResetTokenService>(), Substitute.For<IBackupCodeService>(),
            Substitute.For<IStepUpService>(), Substitute.For<IPasswordHasher>(), Substitute.For<ISignInMethodReader>(),
            new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.VerifyLogin(new TotpLoginVerifyRequest("challenge-token", "123456", null), CancellationToken.None);

        await sessionStore.Received(1).CreateSessionAsync(
            UserId, Arg.Any<CurrentUserResponse>(), link?.ProviderId, link?.RefreshToken, link?.AccessTokenExpiresAt, Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Links))]
    public async Task A_passkey_sign_in_opens_the_session_with_the_provider_link_its_challenge_carried(FederatedSessionLink? link)
    {
        var webAuthnService = Substitute.For<IWebAuthnService>();
        webAuthnService.VerifyAssertionAsync("challenge-token", null, "{}", Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new WebAuthnVerifyAssertionResult(UserId, link is null ? "password" : "oidc") { Federation = link });
        var controller = new WebAuthnController(
            webAuthnService, Substitute.For<IStepUpService>(), authService, Substitute.For<ISignInMethodReader>(), sessionStore)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.VerifyAssertion(new WebAuthnVerifyAssertionRequest("challenge-token", "{}"), CancellationToken.None);

        await sessionStore.Received(1).CreateSessionAsync(
            UserId, Arg.Any<CurrentUserResponse>(), link?.ProviderId, link?.RefreshToken, link?.AccessTokenExpiresAt, Arg.Any<CancellationToken>());
    }
}
