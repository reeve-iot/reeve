using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class AuthControllerLocalLoginAuditTests
{
    [Theory]
    [InlineData(true, """{"UserName":"ghost-admin","Reason":"Local login disabled"}""")]
    [InlineData(false, """{"Reason":"Local login disabled"}""")]
    public async Task A_sign_in_refused_while_local_login_is_disabled_records_the_typed_name_only_when_sign_in_data_is_logged(bool logged, string metadata)
    {
        var request = new LoginRequest("ghost-admin", "Pa55!word-typed");
        var authService = Substitute.For<IAuthService>();
        authService.LoginAsync(request, Arg.Any<System.Net.IPAddress?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new LocalLoginDisabledException());
        var auditWriter = Substitute.For<IAuditWriter>();
        AuditEntry? written = null;
        await auditWriter.WriteAsync(Arg.Do<AuditEntry>(entry => written = entry), Arg.Any<CancellationToken>());
        var controller = new AuthController(
            authService, Substitute.For<ISessionStore>(), auditWriter, Substitute.For<IOidcHandoffStore>(),
            DeploymentCapabilities.All, SignInAudits.With(logged))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = Substitute.For<IServiceProvider>() } },
        };

        await controller.Login(request, CancellationToken.None);

        written.Should().NotBeNull();
        written!.Action.Should().Be("auth.login.failed");
        written.EntityType.Should().Be("User");
        written.ActorUserId.Should().BeNull();
        JsonSerializer.Serialize(written.Metadata).Should().Be(metadata);
    }
}
