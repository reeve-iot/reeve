using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Administration;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Xunit;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Tests.Controllers;

public sealed class AdminCredentialSelfTargetTests : IAsyncDisposable
{
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();
    private readonly ITotpService _totp = Substitute.For<ITotpService>();
    private readonly ITotpResetTokenService _resetTokens = Substitute.For<ITotpResetTokenService>();
    private readonly IWebAuthnService _webAuthn = Substitute.For<IWebAuthnService>();
    private readonly IAdministrationService _administration = Substitute.For<IAdministrationService>();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    public static TheoryData<string> FactorClears => ["clear 2fa", "clear totp", "clear webauthn", "clear credential"];

    private T WithUser<T>(T controller, string? authorization = null) where T : ControllerBase
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _actorId.ToString())], "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };
        if (authorization is not null)
        {
            httpContext.Request.Headers.Authorization = authorization;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private async Task<IActionResult> Run(string operation, Guid targetUserId)
    {
        _dbContext.Users.Add(new User(_otherUserId, "other", "Other", null, UserStatus.Active, false));
        var enrollment = UserTotpEnrollment.Create(Guid.NewGuid(), _otherUserId, [1], DateTimeOffset.UtcNow);
        enrollment.Confirm(DateTimeOffset.UtcNow);
        _dbContext.UserTotpEnrollments.Add(enrollment);
        await _dbContext.SaveChangesAsync();
        var authorization = Substitute.For<AppAuthorizationService>();
        var twoFactor = WithUser(new AdminTwoFactorController(
            authorization, _dbContext, Substitute.For<IAuditWriter>(), _totp, _resetTokens, DeploymentCapabilities.All));
        var credentials = WithUser(new AdminUserCredentialsController(
            Substitute.For<IPersonalAccessTokenService>(), authorization, _dbContext, _totp, _webAuthn, DeploymentCapabilities.All));
        var token = CancellationToken.None;
        return operation switch
        {
            "clear 2fa" => await twoFactor.Clear(targetUserId, token),
            "issue 2fa reset link" => await twoFactor.IssueResetLink(targetUserId, token),
            "clear totp" => await credentials.ClearTotp(targetUserId, token),
            "clear webauthn" => (await credentials.ClearWebAuthn(targetUserId, token)).Result!,
            "clear credential" => await credentials.ClearGenericCredential(targetUserId, "webauthn", token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };
    }

    [Theory]
    [MemberData(nameof(FactorClears))]
    [InlineData("issue 2fa reset link")]
    public async Task An_administrator_cannot_clear_or_reset_their_own_second_factor_through_the_admin_routes(string operation)
    {
        var result = await Run(operation, _actorId);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await _totp.DidNotReceiveWithAnyArgs().ClearEnrollmentAsync(default, default!, default);
        await _webAuthn.DidNotReceiveWithAnyArgs().AdminClearAllAsync(default, default, default, default);
        await _resetTokens.DidNotReceiveWithAnyArgs().IssueResetTokenAsync(default, default, default);
    }

    [Theory]
    [MemberData(nameof(FactorClears))]
    [InlineData("issue 2fa reset link")]
    public async Task The_same_clear_or_reset_on_another_user_goes_through(string operation)
    {
        var result = await Run(operation, _otherUserId);

        result.Should().Match<IActionResult>(r => r is NoContentResult || r is OkObjectResult);
    }

    [Fact]
    public async Task A_token_cannot_set_a_password_through_the_user_edit_route()
    {
        var controller = WithUser(new AdminController(_administration), "Bearer pat_example");

        var result = await controller.UpdateUser(_otherUserId, new UpdateAdminUserRequest("Other", null, "Active", "Pa55!word-new"), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await _administration.DidNotReceiveWithAnyArgs().UpdateUserAsync(default, default, default!, default, default);
    }

    [Fact]
    public async Task A_token_may_still_edit_a_profile_without_a_password()
    {
        var controller = WithUser(new AdminController(_administration), "Bearer pat_example");

        await controller.UpdateUser(_otherUserId, new UpdateAdminUserRequest("Other", null, "Active", null), CancellationToken.None);

        await _administration.ReceivedWithAnyArgs(1).UpdateUserAsync(default, default, default!, default, default);
    }

    [Fact]
    public async Task A_session_may_set_another_users_password()
    {
        var controller = WithUser(new AdminController(_administration));

        await controller.UpdateUser(_otherUserId, new UpdateAdminUserRequest("Other", null, "Active", "Pa55!word-new"), CancellationToken.None);

        await _administration.ReceivedWithAnyArgs(1).UpdateUserAsync(default, default, default!, default, default);
    }
}
