using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Infrastructure.Secrets;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class SecretProvidersControllerTests
{
    private const string FixtureSecret = "provider-secret-value";

    [Fact]
    public async Task List_returns_picker_metadata_without_health_or_operational_calls()
    {
        var provider = Substitute.For<ISecretProvider>();
        Configure(provider, "home");
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.Providers.Returns([provider]);

        var response = (await Controller(registry, Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(), Guid.NewGuid())
            .List(CancellationToken.None)).Should().BeOfType<OkObjectResult>().Subject.Value!
            .Should().BeOfType<SecretProvidersResponseDto>().Subject;

        var projection = response.Providers.Should().ContainSingle().Subject;
        projection.Id.Should().Be("home");
        projection.HealthStatus.Should().Be("unknown");
        projection.Address.Should().BeNull();
        projection.LastCheckedAt.Should().BeNull();
        projection.HealthReason.Should().BeNull();
        await provider.DidNotReceive().CheckHealthAsync(Arg.Any<CancellationToken>());
        _ = provider.DidNotReceive().OperationalDetails;
    }

    [Fact]
    public async Task Status_uses_cached_health_mapping_without_running_provider_checks_or_exposing_secrets()
    {
        var actor = Guid.NewGuid();
        var healthy = Substitute.For<ISecretProvider>();
        var degraded = Substitute.For<ISecretProvider>();
        var unknown = Substitute.For<ISecretProvider>();
        Configure(healthy, "healthy");
        Configure(degraded, "degraded");
        Configure(unknown, "unknown");
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.Providers.Returns([healthy, degraded, unknown]);
        var snapshot = new SecretProviderHealthSnapshot();
        snapshot.Set("healthy", "healthy", "stale reason", DateTimeOffset.UtcNow);
        snapshot.Set("degraded", "degraded", "provider unavailable", DateTimeOffset.UtcNow);
        var response = (await Controller(registry, Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(), actor, snapshot)
            .Status(CancellationToken.None)).Should().BeOfType<OkObjectResult>().Subject.Value!;
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain("stale reason").And.NotContain("role-id").And.NotContain("secret-token");
        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement.GetProperty("providers").EnumerateArray().ToArray();
        rows.Select(row => row.GetProperty("healthStatus").GetString()).Should().Equal("healthy", "degraded", "unknown");
        rows[1].GetProperty("healthReason").GetString().Should().Be("provider unavailable");
        rows[2].GetProperty("lastCheckedAt").ValueKind.Should().Be(JsonValueKind.Null);
        foreach (var provider in new[] { healthy, degraded, unknown }) await provider.DidNotReceive().CheckHealthAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Test_returns_only_resolution_status_and_length_and_audits_without_value()
    {
        var actor = Guid.NewGuid();
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/config", "token", null, Arg.Any<CancellationToken>())
            .Returns(new SecretValue(FixtureSecret));
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.TryGet("home-vault", out Arg.Any<ISecretProvider>()!)
            .Returns(call => { call[1] = provider; return true; });
        var authorization = Substitute.For<IAuthorizationService>();
        var audit = Substitute.For<IAuditWriter>();
        var controller = Controller(registry, authorization, audit, actor);

        var result = await controller.Test("home-vault", new SecretProviderTestRequestDto("app/config", "token"), CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value!;
        using var responseJson = JsonDocument.Parse(JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        responseJson.RootElement.GetProperty("resolved").GetBoolean().Should().BeTrue();
        responseJson.RootElement.GetProperty("length").GetInt32().Should().Be(FixtureSecret.Length);
        responseJson.RootElement.ToString().Should().NotContain(FixtureSecret);
        await authorization.Received(1).EnsurePermissionAsync(actor, "secrets.bind", Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.test"
            && !JsonSerializer.Serialize(entry.Metadata).Contains(FixtureSecret, StringComparison.Ordinal)
            && HasExpectedLength(entry.Metadata)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Test_refuses_missing_bind_permission_before_resolving()
    {
        var actor = Guid.NewGuid();
        var registry = Substitute.For<ISecretProviderRegistry>();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(actor, "secrets.bind", Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new PermissionDeniedException("secrets.bind"));
        var audit = Substitute.For<IAuditWriter>();

        var result = await Controller(registry, authorization, audit, actor)
            .Test("home-vault", new SecretProviderTestRequestDto("app/config", "token"), CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        registry.DidNotReceive().TryGet(Arg.Any<string>(), out Arg.Any<ISecretProvider>()!);
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Browse_and_versions_require_bind_and_use_host_validated_paths()
    {
        var actor = Guid.NewGuid();
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.SupportsListing.Returns(true);
        provider.SupportsVersions.Returns(true);
        provider.ListAsync("app/config", Arg.Any<CancellationToken>()).Returns(["token"]);
        provider.GetVersionsAsync("app/config", Arg.Any<CancellationToken>()).Returns(["3", "2"]);
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.TryGet("home-vault", out Arg.Any<ISecretProvider>()!)
            .Returns(call => { call[1] = provider; return true; });
        var controller = Controller(registry, Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(), actor);

        var browse = await controller.Browse("home-vault", "app/config", CancellationToken.None);
        var versions = await controller.Versions("home-vault", "app/config", CancellationToken.None);

        browse.Should().BeOfType<OkObjectResult>();
        versions.Should().BeOfType<OkObjectResult>();
        await provider.Received(1).ListAsync("app/config", Arg.Any<CancellationToken>());
        await provider.Received(1).GetVersionsAsync("app/config", Arg.Any<CancellationToken>());
        (await controller.Browse("home-vault", "outside/config", CancellationToken.None))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        await provider.DidNotReceive().ListAsync("outside/config", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Browse_returns_forbid_without_calling_provider_when_bind_is_denied()
    {
        var actor = Guid.NewGuid();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(actor, "secrets.bind", Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new PermissionDeniedException("secrets.bind"));
        var registry = Substitute.For<ISecretProviderRegistry>();

        var result = await Controller(registry, authorization, Substitute.For<IAuditWriter>(), actor)
            .Browse("home-vault", "app/config", CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        registry.DidNotReceive().TryGet(Arg.Any<string>(), out Arg.Any<ISecretProvider>()!);
    }

    [Fact]
    public Task Policy_exposes_only_the_boolean_without_secrets_bind()
    {
        var actor = Guid.NewGuid();
        var result = Controller(Substitute.For<ISecretProviderRegistry>(),
            Substitute.For<IAuthorizationService>(), Substitute.For<IAuditWriter>(), actor).Policy(CancellationToken.None);

        var json = JsonSerializer.Serialize(((OkObjectResult)result).Value);
        json.Should().Contain("RequireReferences").And.NotContain("provider");
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Test_audits_unexpected_provider_failure_without_exposing_its_message()
    {
        var actor = Guid.NewGuid();
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/config", "token", null, Arg.Any<CancellationToken>())
            .Returns<SecretValue>(_ => throw new InvalidOperationException("private provider response"));
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.TryGet("home-vault", out Arg.Any<ISecretProvider>()!)
            .Returns(call => { call[1] = provider; return true; });
        var audit = Substitute.For<IAuditWriter>();

        var result = await Controller(registry, Substitute.For<IAuthorizationService>(), audit, actor)
            .Test("home-vault", new SecretProviderTestRequestDto("app/config", "token"), CancellationToken.None);

        var json = JsonSerializer.Serialize(((OkObjectResult)result).Value);
        json.Should().Contain("Unavailable").And.NotContain("private provider response");
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.test"
            && !JsonSerializer.Serialize(entry.Metadata).Contains("private provider response", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Test_propagates_cancellation_and_audits_it_as_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var actor = Guid.NewGuid();
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/config", "token", null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromCanceled<SecretValue>(cancellation.Token));
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.TryGet("home-vault", out Arg.Any<ISecretProvider>()!)
            .Returns(call => { call[1] = provider; return true; });
        var audit = Substitute.For<IAuditWriter>();

        var act = () => Controller(registry, Substitute.For<IAuthorizationService>(), audit, actor)
            .Test("home-vault", new SecretProviderTestRequestDto("app/config", "token"), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.test"
            && JsonSerializer.Serialize(entry.Metadata).Contains("Cancelled", StringComparison.Ordinal)), CancellationToken.None);
    }

    private static bool HasExpectedLength(object? metadata)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(metadata));
        return json.RootElement.GetProperty("length").GetInt32() == FixtureSecret.Length;
    }

    private static void Configure(ISecretProvider provider, string id)
    {
        provider.Id.Returns(id);
        provider.Type.Returns("vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.SupportsListing.Returns(true);
        provider.SupportsVersions.Returns(true);
        provider.OperationalDetails.Returns(new SecretProviderOperationalDetails("https://vault.example", "secret", "token"));
    }

    private static SecretProvidersController Controller(ISecretProviderRegistry registry,
        IAuthorizationService authorization, IAuditWriter audit, Guid actor, SecretProviderHealthSnapshot? healthSnapshot = null)
    {
        var options = Substitute.For<IOptionsMonitor<SecretReferenceOptions>>();
        options.CurrentValue.Returns(new SecretReferenceOptions { RequireReferences = true });
        var controller = new SecretProvidersController(registry, authorization, audit,
            options, new SecretDiagnosticsSnapshot(), healthSnapshot ?? new SecretProviderHealthSnapshot(),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, actor.ToString())], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }
}
