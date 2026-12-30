using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Tests.Controllers;

public sealed class AdminUserManagementCapabilityTests : IAsyncDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.UserManagement);

    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();
    private readonly IPersonalAccessTokenService _tokens = Substitute.For<IPersonalAccessTokenService>();
    private readonly ITotpResetTokenService _resetTokens = Substitute.For<ITotpResetTokenService>();
    private readonly IBackupCodeService _backupCodes = Substitute.For<IBackupCodeService>();
    private readonly ITotpService _totp = Substitute.For<ITotpService>();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    public static TheoryData<string> Operations =>
    [
        "revoke one token", "revoke all tokens", "clear 2fa", "issue 2fa reset link", "clear totp", "clear credential",
    ];

    private T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _actorId.ToString())], "test")),
            },
        };
        return controller;
    }

    private Task<IActionResult> Run(IDeploymentCapabilities capabilities, string operation)
    {
        var authorization = Substitute.For<AppAuthorizationService>();
        var audit = Substitute.For<IAuditWriter>();
        var token = CancellationToken.None;
        switch (operation)
        {
            case "revoke one token":
                return WithUser(new AdminPersonalAccessTokensController(_tokens, authorization, _dbContext, capabilities))
                    .Revoke(_targetId, Guid.NewGuid(), token);
            case "revoke all tokens":
                return WithUser(new AdminPersonalAccessTokensController(_tokens, authorization, _dbContext, capabilities))
                    .RevokeAll(_targetId, token);
            case "clear 2fa":
                return WithUser(new AdminTwoFactorController(authorization, _dbContext, audit, _totp, _resetTokens, capabilities))
                    .Clear(_targetId, token);
            case "issue 2fa reset link":
                return WithUser(new AdminTwoFactorController(authorization, _dbContext, audit, _totp, _resetTokens, capabilities))
                    .IssueResetLink(_targetId, token);
            case "clear totp":
                return WithUser(Credentials(authorization, capabilities)).ClearTotp(_targetId, token);
            case "clear credential":
                return WithUser(Credentials(authorization, capabilities)).ClearGenericCredential(_targetId, "totp", token);
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    private AdminUserCredentialsController Credentials(AppAuthorizationService authorization, IDeploymentCapabilities capabilities) =>
        new(_tokens, authorization, _dbContext, _totp, Substitute.For<IWebAuthnService>(), capabilities);

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Write_is_refused_when_user_management_is_off(string operation)
    {
        var act = () => Run(Off, operation);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("user-management");
        await _tokens.DidNotReceiveWithAnyArgs().RevokeAsync(default, default, default!, default);
        await _tokens.DidNotReceiveWithAnyArgs().RevokeAllForUserAsync(default, default!, default, default);
        await _totp.DidNotReceiveWithAnyArgs().ClearEnrollmentAsync(default, default!, default);
        await _resetTokens.DidNotReceiveWithAnyArgs().IssueResetTokenAsync(default, default, default);
    }

    private async Task<AdminUserCredentialsController> RealServiceCredentials(IDeploymentCapabilities capabilities)
    {
        _dbContext.Users.Add(new User(_targetId, "target", "Target", null, UserStatus.Active, false));
        await _dbContext.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var tokens = new PersonalAccessTokenService(
            _dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance,
            Substitute.For<IHubCredentialRevocationNotifier>(), capabilities, AccessViews.Over(_dbContext), new DatabaseUserGrantSource(_dbContext));
        var options = Options.Create(new WebAuthnOptions
        {
            RpId = "test.example.com",
            RpName = "Reeve Test",
            AllowedOrigins = ["https://test.example.com"],
            ChallengeTtlSeconds = 300,
        });
        var webAuthn = new WebAuthnService(
            _dbContext, Substitute.For<IWebAuthnChallengeStore>(), Substitute.For<ITotpChallengeStore>(),
            new Pbkdf2PasswordHasher(), clock, Substitute.For<IAuditWriter>(), _backupCodes, capabilities, options);
        return WithUser(new AdminUserCredentialsController(
            tokens, Substitute.For<AppAuthorizationService>(), _dbContext, _totp, webAuthn, capabilities));
    }

    [Fact]
    public async Task Clearing_passkeys_and_revoking_all_tokens_are_refused_through_the_services_when_user_management_is_off()
    {
        var controller = await RealServiceCredentials(Off);

        var clearPasskeys = () => controller.ClearWebAuthn(_targetId, CancellationToken.None);
        var revokeAll = () => controller.RevokeAllTokens(_targetId, CancellationToken.None);

        (await clearPasskeys.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("user-management");
        (await revokeAll.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("user-management");
    }

    [Fact]
    public async Task Clearing_passkeys_and_revoking_all_tokens_work_when_user_management_is_on()
    {
        var controller = await RealServiceCredentials(DeploymentCapabilities.All);

        (await controller.ClearWebAuthn(_targetId, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.RevokeAllTokens(_targetId, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Write_passes_the_gate_when_user_management_is_on(string operation)
    {
        var result = await Run(DeploymentCapabilities.All, operation);

        result.Should().BeOfType<NotFoundObjectResult>();
    }
}
