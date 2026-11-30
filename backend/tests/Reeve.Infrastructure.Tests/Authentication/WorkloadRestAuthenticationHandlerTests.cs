using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WorkloadRestAuthenticationHandlerTests
{
    private const string ValidHeader = "Bearer rwt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public async Task Valid_active_token_authenticates_with_instance_and_plugin_instance_claims()
    {
        var instanceId = Guid.NewGuid();
        var pluginInstanceId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();

        var tokenService = Substitute.For<IWorkloadTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ActiveToken(tokenId, instanceId));

        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.GetByIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Instance(instanceId, pluginInstanceId));

        var handler = await CreateHandlerAsync(tokenService, repository, ValidHeader);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeTrue();
        var principal = result.Principal!;
        principal.FindFirst(ClaimTypes.NameIdentifier)!.Value.Should().Be(instanceId.ToString());
        principal.FindFirst(AuthenticationConstants.TokenTypeClaim)!.Value
            .Should().Be(WorkloadRestAuthenticationDefaults.TokenType);
        principal.FindFirst(WorkloadRestClaims.InstanceIdClaim)!.Value.Should().Be(instanceId.ToString());
        principal.FindFirst(WorkloadRestClaims.PluginInstanceIdClaim)!.Value.Should().Be(pluginInstanceId.ToString());
        principal.FindFirst(WorkloadRestClaims.TokenIdClaim)!.Value.Should().Be(tokenId.ToString());
        principal.HasClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("Bearer pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig")]
    [InlineData("Bearer shp_something")]
    public async Task Non_rwt_bearer_returns_no_result_so_other_schemes_handle_it(string header)
    {
        var tokenService = Substitute.For<IWorkloadTokenService>();
        var repository = Substitute.For<IWorkloadInstanceRepository>();

        var handler = await CreateHandlerAsync(tokenService, repository, header);

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        await tokenService.DidNotReceive().ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_authorization_header_returns_no_result()
    {
        var tokenService = Substitute.For<IWorkloadTokenService>();
        var repository = Substitute.For<IWorkloadInstanceRepository>();

        var handler = await CreateHandlerAsync(tokenService, repository, authorizationHeader: null);

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        await tokenService.DidNotReceive().ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Expired_revoked_or_unknown_token_fails_closed()
    {
        var tokenService = Substitute.For<IWorkloadTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((WorkloadTokenInfo?)null);
        var repository = Substitute.For<IWorkloadInstanceRepository>();

        var handler = await CreateHandlerAsync(tokenService, repository, ValidHeader);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
        result.None.Should().BeFalse();
        await repository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Valid_token_whose_instance_row_is_missing_fails_closed()
    {
        var instanceId = Guid.NewGuid();
        var tokenService = Substitute.For<IWorkloadTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ActiveToken(Guid.NewGuid(), instanceId));
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.GetByIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns((WorkloadInstance?)null);

        var handler = await CreateHandlerAsync(tokenService, repository, ValidHeader);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Valid_token_whose_instance_is_terminating_fails_closed()
    {
        var instanceId = Guid.NewGuid();
        var terminating = Instance(instanceId, Guid.NewGuid());
        terminating.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, DateTimeOffset.UtcNow);

        var tokenService = Substitute.For<IWorkloadTokenService>();
        tokenService.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ActiveToken(Guid.NewGuid(), instanceId));
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(terminating);

        var handler = await CreateHandlerAsync(tokenService, repository, ValidHeader);

        var result = await handler.AuthenticateAsync();

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Token_supplied_only_in_query_string_is_not_authenticated()
    {
        var tokenService = Substitute.For<IWorkloadTokenService>();
        var repository = Substitute.For<IWorkloadInstanceRepository>();

        var handler = await CreateHandlerAsync(
            tokenService,
            repository,
            authorizationHeader: null,
            queryString: "?access_token=rwt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        var result = await handler.AuthenticateAsync();

        result.None.Should().BeTrue();
        await tokenService.DidNotReceive().ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static WorkloadTokenInfo ActiveToken(Guid tokenId, Guid instanceId) => new(
        Id: tokenId,
        InstanceId: instanceId,
        Prefix: "rwt_aaaa",
        CreatedAtUtc: DateTimeOffset.UtcNow,
        ExpiresAtUtc: null,
        RevokedAtUtc: null,
        IsActive: true);

    private static WorkloadInstance Instance(Guid id, Guid pluginInstanceId) =>
        WorkloadInstance.Create(id, pluginInstanceId, "acme.plugin", "sidecar", DateTimeOffset.UtcNow);

    private static async Task<WorkloadRestAuthenticationHandler> CreateHandlerAsync(
        IWorkloadTokenService tokenService,
        IWorkloadInstanceRepository repository,
        string? authorizationHeader,
        string? queryString = null)
    {
        var optionsMonitor = Substitute.For<IOptionsMonitor<WorkloadRestAuthenticationOptions>>();
        optionsMonitor.Get(WorkloadRestAuthenticationDefaults.SchemeName).Returns(new WorkloadRestAuthenticationOptions());
        optionsMonitor.CurrentValue.Returns(new WorkloadRestAuthenticationOptions());

        var handler = new WorkloadRestAuthenticationHandler(
            optionsMonitor,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            tokenService,
            repository);

        var scheme = new AuthenticationScheme(
            WorkloadRestAuthenticationDefaults.SchemeName,
            displayName: null,
            handlerType: typeof(WorkloadRestAuthenticationHandler));
        var httpContext = new DefaultHttpContext();
        if (authorizationHeader is not null)
        {
            httpContext.Request.Headers.Authorization = authorizationHeader;
        }

        if (queryString is not null)
        {
            httpContext.Request.QueryString = new QueryString(queryString);
        }

        await handler.InitializeAsync(scheme, httpContext);
        return handler;
    }
}

public sealed class WorkloadRestSchemeSelectorTests
{
    [Theory]
    [InlineData("Bearer rwt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("bearer rwt_lowercasebearer")]
    public void Rwt_bearer_selects_workload_rest(string header)
        => WorkloadRestAuthenticationDefaults.SelectScheme(header)
            .Should().Be(WorkloadRestAuthenticationDefaults.SchemeName);

    [Fact]
    public void Pat_bearer_still_selects_pat()
        => WorkloadRestAuthenticationDefaults.SelectScheme("Bearer pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")
            .Should().Be(PatAuthenticationDefaults.SchemeName);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public void Cookie_or_other_credential_selects_session_cookie(string? header)
        => WorkloadRestAuthenticationDefaults.SelectScheme(header)
            .Should().Be(SessionCookieDefaults.SchemeName);
}
