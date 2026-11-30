using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class AuthControllerLogoutAllTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly ISessionStore _sessionStore = Substitute.For<ISessionStore>();

    private AuthController Controller(IDeploymentCapabilities capabilities)
    {
        var controller = new AuthController(
            Substitute.For<IAuthService>(),
            _sessionStore,
            Substitute.For<IAuditWriter>(),
            Substitute.For<ISafeModeState>(),
            Substitute.For<IOidcHandoffStore>(),
            capabilities)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _userId.ToString())], "test")),
                },
            },
        };
        return controller;
    }

    [Fact]
    public async Task Signing_out_every_session_is_refused_while_account_self_service_is_switched_off()
    {
        var controller = Controller(DeploymentCapabilities.Off(CapabilitySwitches.AccountSelfService));

        var act = () => controller.LogoutAll(CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("account-self-service");
        await _sessionStore.DidNotReceiveWithAnyArgs().DeleteAllUserSessionsAsync(default, default);
    }

    [Fact]
    public async Task Signing_out_every_session_deletes_them_while_account_self_service_is_on()
    {
        var result = await Controller(DeploymentCapabilities.All).LogoutAll(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await _sessionStore.Received(1).DeleteAllUserSessionsAsync(_userId, Arg.Any<CancellationToken>());
    }
}
