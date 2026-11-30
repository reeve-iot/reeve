using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PatAuthenticationHandlerTests
{
    [Theory]
    [InlineData(PatRejectionReason.InvalidFormat, "invalid_format")]
    [InlineData(PatRejectionReason.NotFound, "not_found")]
    [InlineData(PatRejectionReason.Expired, "expired")]
    [InlineData(PatRejectionReason.Revoked, "revoked")]
    public void ToSnakeCase_returns_spec_mandated_literal(PatRejectionReason reason, string expected)
    {
        PatAuthenticationHandler.ToSnakeCase(reason).Should().Be(expected);
    }

    [Theory]
    [InlineData(PatRejectionReason.InvalidFormat, "Bearer pat_short")]
    [InlineData(PatRejectionReason.NotFound, "Bearer pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task A_rejection_that_names_no_known_token_writes_no_audit_row(
        PatRejectionReason reason,
        string authorizationHeader)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Failure(reason));

        var handler = await CreateHandlerAsync(tokenService, auditWriter, authorizationHeader);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.None.Should().BeFalse();
        auditWriter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(PatRejectionReason.Expired, "expired")]
    [InlineData(PatRejectionReason.Revoked, "revoked")]
    public async Task A_rejection_of_a_known_token_writes_one_audit_row_naming_it(
        PatRejectionReason reason,
        string expectedReasonLiteral)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        var tokenId = Guid.NewGuid();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Failure(reason, tokenId));

        var handler = await CreateHandlerAsync(tokenService, auditWriter, "Bearer pat_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        var calls = auditWriter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .ToList();
        calls.Should().HaveCount(1);
        var entry = (AuditEntry)calls[0].GetArguments()[0]!;
        entry.Action.Should().Be("auth.pat.rejected");
        entry.EntityId.Should().Be(tokenId);
        var reasonValue = entry.Metadata!.GetType().GetProperty("reason")!.GetValue(entry.Metadata) as string;
        reasonValue.Should().Be(expectedReasonLiteral);
    }

    [Fact]
    public async Task HandleAuthenticateAsync_returns_no_result_when_authorization_header_missing()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();

        var handler = await CreateHandlerAsync(tokenService, auditWriter, authorizationHeader: null);

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        await tokenService.DidNotReceive().ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        auditWriter.DidNotReceive().WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).GetAwaiter();
    }

    [Fact]
    public async Task HandleAuthenticateAsync_returns_no_result_when_bearer_token_is_not_pat()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();

        var handler = await CreateHandlerAsync(tokenService, auditWriter, "Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig");

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        await tokenService.DidNotReceive().ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAuthenticateAsync_returns_success_for_valid_token()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        var tokenId = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "Pat"));
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var handler = await CreateHandlerAsync(tokenService, auditWriter, "Bearer pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        auditWriter.DidNotReceive().WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).GetAwaiter();
    }

    private static async Task<PatAuthenticationHandler> CreateHandlerAsync(
        IPersonalAccessTokenService tokenService,
        IAuditWriter auditWriter,
        string? authorizationHeader)
    {
        var optionsMonitor = Substitute.For<IOptionsMonitor<PatAuthenticationOptions>>();
        optionsMonitor.Get(PatAuthenticationDefaults.SchemeName).Returns(new PatAuthenticationOptions());
        optionsMonitor.CurrentValue.Returns(new PatAuthenticationOptions());

        var loggerFactory = NullLoggerFactory.Instance;
        var encoder = UrlEncoder.Default;
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var scopeServices = Substitute.For<IServiceProvider>();
        scopeServices.GetService(typeof(IPersonalAccessTokenService)).Returns(tokenService);
        scope.ServiceProvider.Returns(scopeServices);
        scopeFactory.CreateScope().Returns(scope);
        var handler = new PatAuthenticationHandler(optionsMonitor, loggerFactory, encoder, tokenService, auditWriter, scopeFactory);

        var scheme = new AuthenticationScheme(PatAuthenticationDefaults.SchemeName, displayName: null, handlerType: typeof(PatAuthenticationHandler));
        var httpContext = new DefaultHttpContext();
        if (authorizationHeader is not null)
        {
            httpContext.Request.Headers.Authorization = authorizationHeader;
        }

        await handler.InitializeAsync(scheme, httpContext);
        return handler;
    }
}
