using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PatAuthenticationHandlerIpTests
{
    private const string ValidTokenRaw = "pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ValidAuthHeader = $"Bearer {ValidTokenRaw}";

    private static ClaimsPrincipal BuildPrincipalWithIpAllowlist(string? ipAllowlistJson, Guid? tokenId = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(PatScopeClaims.TokenIdClaim, (tokenId ?? Guid.NewGuid()).ToString()),
        };
        if (ipAllowlistJson is not null)
        {
            claims.Add(new(PatScopeClaims.IpAllowlistJsonClaim, ipAllowlistJson));
        }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Pat"));
    }

    private static async Task<PatAuthenticationHandler> CreateHandlerAsync(
        IPersonalAccessTokenService tokenService,
        IAuditWriter auditWriter,
        string authorizationHeader,
        IPAddress? remoteIp = null)
    {
        var optionsMonitor = Substitute.For<IOptionsMonitor<PatAuthenticationOptions>>();
        optionsMonitor.Get(PatAuthenticationDefaults.SchemeName).Returns(new PatAuthenticationOptions());
        optionsMonitor.CurrentValue.Returns(new PatAuthenticationOptions());

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var scopeServices = Substitute.For<IServiceProvider>();
        scopeServices.GetService(typeof(IPersonalAccessTokenService)).Returns(tokenService);
        scope.ServiceProvider.Returns(scopeServices);
        scopeFactory.CreateScope().Returns(scope);

        var handler = new PatAuthenticationHandler(
            optionsMonitor, NullLoggerFactory.Instance, UrlEncoder.Default, tokenService, auditWriter, new PatRejectionWindow(TimeProvider.System), scopeFactory);

        var scheme = new AuthenticationScheme(PatAuthenticationDefaults.SchemeName, null, typeof(PatAuthenticationHandler));
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Authorization = authorizationHeader;

        if (remoteIp is not null)
        {
            var connectionFeature = new HttpConnectionFeature { RemoteIpAddress = remoteIp };
            httpContext.Features.Set<IHttpConnectionFeature>(connectionFeature);
        }

        await handler.InitializeAsync(scheme, httpContext);
        return handler;
    }

    [Fact]
    public async Task No_allowlist_configured_request_from_any_ip_succeeds()
    {
        var tokenId = Guid.NewGuid();
        var principal = BuildPrincipalWithIpAllowlist(ipAllowlistJson: null, tokenId: tokenId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var handler = await CreateHandlerAsync(
            tokenService, auditWriter, ValidAuthHeader,
            remoteIp: IPAddress.Parse("192.168.1.1"));

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue("no allowlist means no IP restriction");
        auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "auth.pat.ip-mismatch"),
            Arg.Any<CancellationToken>()).GetAwaiter();
    }

    [Fact]
    public async Task Request_from_allowed_cidr_succeeds_no_audit()
    {
        var tokenId = Guid.NewGuid();
        var principal = BuildPrincipalWithIpAllowlist("[\"10.0.0.0/8\"]", tokenId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var handler = await CreateHandlerAsync(
            tokenService, auditWriter, ValidAuthHeader,
            remoteIp: IPAddress.Parse("10.0.0.5"));

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue("10.0.0.5 is in 10.0.0.0/8");
    }

    [Fact]
    public async Task Request_from_disallowed_ip_fails_and_emits_ip_mismatch_audit()
    {
        var tokenId = Guid.NewGuid();
        var principal = BuildPrincipalWithIpAllowlist("[\"10.0.0.0/8\"]", tokenId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var handler = await CreateHandlerAsync(
            tokenService, auditWriter, ValidAuthHeader,
            remoteIp: IPAddress.Parse("192.168.1.1"));

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse("192.168.1.1 is NOT in 10.0.0.0/8");

        var auditCalls = auditWriter.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .ToList();
        auditCalls.Should().HaveCount(1);
        var entry = (AuditEntry)auditCalls[0].GetArguments()[0]!;
        entry.Action.Should().Be("auth.pat.ip-mismatch");
        var reasonProp = entry.Metadata?.GetType().GetProperty("reason");
        reasonProp.Should().NotBeNull();
        (reasonProp!.GetValue(entry.Metadata) as string).Should().Be("ip_not_allowed");
    }

    [Fact]
    public async Task Request_with_ipv4_mapped_ipv6_source_ip_matches_ipv4_allowlist()
    {
        var tokenId = Guid.NewGuid();
        var principal = BuildPrincipalWithIpAllowlist("[\"10.0.0.0/8\"]", tokenId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var mappedIp = IPAddress.Parse("::ffff:10.0.0.5");
        mappedIp.IsIPv4MappedToIPv6.Should().BeTrue("test precondition");

        var handler = await CreateHandlerAsync(
            tokenService, auditWriter, ValidAuthHeader,
            remoteIp: mappedIp);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue(
            "::ffff:10.0.0.5 must match 10.0.0.0/8 after IPv4-mapped-IPv6 unwrap");
    }

    [Fact]
    public async Task Request_with_null_remote_ip_and_allowlist_configured_fails()
    {
        var tokenId = Guid.NewGuid();
        var principal = BuildPrincipalWithIpAllowlist("[\"10.0.0.0/8\"]", tokenId);
        var auditWriter = Substitute.For<IAuditWriter>();
        var tokenService = Substitute.For<IPersonalAccessTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, principal));

        var handler = await CreateHandlerAsync(
            tokenService, auditWriter, ValidAuthHeader,
            remoteIp: null);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse(
            "when an allowlist is configured and the source IP cannot be resolved, deny by default");
    }

    [Theory]
    [InlineData(PatRejectionReason.IpNotAllowed, "ip_not_allowed")]
    public void ToSnakeCase_maps_ip_not_allowed_reason(PatRejectionReason reason, string expected)
    {
        PatAuthenticationHandler.ToSnakeCase(reason).Should().Be(expected);
    }
}
