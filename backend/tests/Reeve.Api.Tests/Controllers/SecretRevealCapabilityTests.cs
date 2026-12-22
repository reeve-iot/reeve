using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Xunit;
using AppAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Tests.Controllers;

public sealed class SecretRevealCapabilityTests : IAsyncDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.SecretReveal);

    private readonly ReeveDbContext _db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _db.DisposeAsync();

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")),
            },
        };
        return controller;
    }

    private static ISecretProvider Provider()
    {
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("home");
        provider.Type.Returns("vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.SupportsListing.Returns(true);
        provider.SupportsVersions.Returns(true);
        provider.ListAsync("app/config", Arg.Any<CancellationToken>()).Returns(["key"]);
        provider.GetVersionsAsync("app/config", Arg.Any<CancellationToken>()).Returns(["2", "1"]);
        provider.OperationalDetails.Returns(new SecretProviderOperationalDetails("https://vault.example", "secret", "token"));
        return provider;
    }

    private static SecretProvidersController Providers(IDeploymentCapabilities capabilities, ISecretProvider provider)
    {
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.Providers.Returns([provider]);
        registry.TryGet("home", out Arg.Any<ISecretProvider>()!).Returns(call =>
        {
            call[1] = provider;
            return true;
        });
        var options = Substitute.For<IOptionsMonitor<SecretReferenceOptions>>();
        options.CurrentValue.Returns(new SecretReferenceOptions());
        return WithUser(new SecretProvidersController(registry, Substitute.For<AppAuthorizationService>(),
            Substitute.For<IAuditWriter>(), options, new SecretDiagnosticsSnapshot(), new SecretProviderHealthSnapshot(), capabilities));
    }

    private StoredSecretsController Stored(IDeploymentCapabilities capabilities, IStepUpService stepUp) =>
        WithUser(new StoredSecretsController(_db, null!, null!, null!, Substitute.For<ISecretProviderRegistry>(),
            Substitute.For<AppAuthorizationService>(), stepUp, Substitute.For<IAuditWriter>(), Substitute.For<ISystemClock>(),
            null!, null!, null!, null!, null!, capabilities));

    private static StoredSecretRevealRequestDto RevealRequest() =>
        new(new StoredSecretLocationDto(StoredSecretLocationKinds.Plugin, Guid.NewGuid(), "apiKey"), "step-up-token");

    [Fact]
    public async Task Reveal_is_refused_when_the_switch_is_off_without_redeeming_the_step_up_token()
    {
        var stepUp = Substitute.For<IStepUpService>();

        var act = () => Stored(Off, stepUp).Reveal(RevealRequest(), CancellationToken.None);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.SecretReveal.Capability);
        await stepUp.DidNotReceive().TryRedeemAsync(
            Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<StepUpPurpose>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reveal_reaches_the_step_up_check_when_the_switch_is_on()
    {
        var stepUp = Substitute.For<IStepUpService>();
        stepUp.TryRedeemAsync(Arg.Any<string>(), Arg.Any<Guid>(), StepUpPurpose.RevealSecret, Arg.Any<CancellationToken>()).Returns(false);

        var result = await Stored(DeploymentCapabilities.All, stepUp).Reveal(RevealRequest(), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await stepUp.Received(1).TryRedeemAsync(
            "step-up-token", Arg.Any<Guid>(), StepUpPurpose.RevealSecret, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Browse_is_refused_when_the_switch_is_off_and_lists_when_on()
    {
        var provider = Provider();

        var refused = () => Providers(Off, provider).Browse("home", "app/config", CancellationToken.None);
        var allowed = await Providers(DeploymentCapabilities.All, provider).Browse("home", "app/config", CancellationToken.None);

        (await refused.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.SecretReveal.Capability);
        allowed.Should().BeOfType<OkObjectResult>();
        await provider.Received(1).ListAsync("app/config", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Versions_is_refused_when_the_switch_is_off_and_lists_when_on()
    {
        var provider = Provider();

        var refused = () => Providers(Off, provider).Versions("home", "app/config", CancellationToken.None);
        var allowed = await Providers(DeploymentCapabilities.All, provider).Versions("home", "app/config", CancellationToken.None);

        (await refused.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.SecretReveal.Capability);
        allowed.Should().BeOfType<OkObjectResult>();
        await provider.Received(1).GetVersionsAsync("app/config", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Provider_list_and_status_stay_open_when_the_switch_is_off()
    {
        var controller = Providers(Off, Provider());

        (await controller.List(CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await controller.Status(CancellationToken.None)).Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Test_reference_stays_open_when_the_switch_is_off()
    {
        var provider = Provider();
        provider.ReadAsync("app/config", "key", null, Arg.Any<CancellationToken>()).Returns(new SecretValue("hunter2"));
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.TryGet("home", out Arg.Any<ISecretProvider>()!).Returns(call => { call[1] = provider; return true; });
        registry.Providers.Returns([provider]);
        var options = Substitute.For<IOptionsMonitor<SecretReferenceOptions>>();
        options.CurrentValue.Returns(new SecretReferenceOptions());
        var controller = WithUser(new SecretProvidersController(registry, Substitute.For<AppAuthorizationService>(),
            Substitute.For<IAuditWriter>(), options, new SecretDiagnosticsSnapshot(), new SecretProviderHealthSnapshot(), Off));

        var result = await controller.Test("home", new SecretProviderTestRequestDto("app/config", "key", null), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SecretProviderTestResponseDto>().Which.Resolved.Should().BeTrue();
    }

    [Fact]
    public async Task Bind_is_not_refused_when_the_switch_is_off()
    {
        var request = new StoredSecretBindRequestDto(new StoredSecretLocationDto(StoredSecretLocationKinds.Plugin, Guid.NewGuid(), "apiKey"), "ref:home:app/config#key");

        var result = await Stored(Off, Substitute.For<IStepUpService>()).Bind(request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<StoredSecretBindResponseDto>()
            .Which.Outcome.Should().Be(StoredSecretBindOutcomes.NotStoredValue);
    }
}
