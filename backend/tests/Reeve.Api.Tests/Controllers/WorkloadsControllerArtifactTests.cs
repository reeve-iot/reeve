using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Microsoft.Extensions.Options;
using Reeve.Api.Tests.Workloads;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Xunit;
using Reeve.Workloads.Providers.Manual;
using WorkloadArtifactResponse = Reeve.Contracts.Workloads.WorkloadArtifactResponse;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadsControllerArtifactTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly Guid ActorUserId = Guid.NewGuid();
    private const string ValidManualUrl = "wss://gw.example";

    private readonly IWorkloadInstanceRepository repository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadProviderRegistry providerRegistry = Substitute.For<IWorkloadProviderRegistry>();
    private readonly IWorkloadOperationsService operations = Substitute.For<IWorkloadOperationsService>();
    private readonly IWorkloadParameterEditGate parameterEdit = Substitute.For<IWorkloadParameterEditGate>();
    private readonly Reeve.Workloads.Core.IWorkloadProviderSwitchService providerSwitch =
        Substitute.For<Reeve.Workloads.Core.IWorkloadProviderSwitchService>();
    private readonly IActiveWorkloadIntentProvider intentProvider = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadTokenService tokenService = Substitute.For<IWorkloadTokenService>();
    private readonly IWorkloadArtifactService artifactService = Substitute.For<IWorkloadArtifactService>();
    private readonly IWorkloadSessionDiagnosticsReader sessionDiagnosticsReader = Substitute.For<IWorkloadSessionDiagnosticsReader>();
    private IWorkloadGatewaySettingsReader gatewaySettings = GatewaySettingsDoubles.Reader(ValidManualUrl);
    private readonly IWorkloadDeploymentContextSource deploymentContextSource = Substitute.For<IWorkloadDeploymentContextSource>();
    private readonly IWorkloadVolumeStatusReader volumeStatusReader = Substitute.For<IWorkloadVolumeStatusReader>();
    private readonly IWorkloadVolumeResizeService volumeResizeService = Substitute.For<IWorkloadVolumeResizeService>();
    private readonly IWorkloadResourceLimitsService resourceLimitsService = Substitute.For<IWorkloadResourceLimitsService>();
    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();

    private WorkloadsController CreateController(Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
    {
        var controller = new WorkloadsController(
            repository, providerRegistry, operations, parameterEdit, Substitute.For<IWorkloadReferenceRolloutService>(), providerSwitch, intentProvider, tokenService,
            artifactService, sessionDiagnosticsReader, gatewaySettings, deploymentContextSource, volumeStatusReader,
            volumeResizeService, resourceLimitsService, authorizationService,
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IPinnedNetworkDriftReader>(),
            capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
        var identity = new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, ActorUserId.ToString()) },
            authenticationType: "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new System.Security.Claims.ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static WorkloadInstance Instance(Guid? id = null)
    {
        var instance = WorkloadInstance.Create(id ?? Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", Now);
        instance.SetProvider(ManualProvider.Id, Now);
        return instance;
    }

    private void GrantApprove(bool granted)
        => authorizationService
            .AuthorizeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.WorkloadsApprove)
            .Returns(granted ? AuthorizationResult.Success() : AuthorizationResult.Failed());

    [Fact]
    public async Task RevealArtifacts_without_workloads_approve_is_403_and_never_renders()
    {
        GrantApprove(false);

        var result = await CreateController().RevealArtifacts(Guid.NewGuid(), "compose", CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await artifactService.DidNotReceive().RenderAsync(
            Arg.Any<Guid>(), Arg.Any<WorkloadArtifactFormatId>(), Arg.Any<bool>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevealArtifacts_with_workloads_approve_renders_with_reveal()
    {
        var id = Guid.NewGuid();
        GrantApprove(true);
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("env"), true, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = WorkloadArtifactFormatId.Parse("env"),
                SecretsRevealed = true,
                Workloads = [],
            });

        var result = await CreateController().RevealArtifacts(id, "env", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadArtifactResponse>()
            .Which.TokenRevealed.Should().BeTrue();
        await artifactService.Received(1).RenderAsync(id, WorkloadArtifactFormatId.Parse("env"), true, ActorUserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevealArtifacts_is_refused_when_workload_operations_is_off_and_the_plain_render_stays_open()
    {
        var id = Guid.NewGuid();
        GrantApprove(true);
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("env"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = WorkloadArtifactFormatId.Parse("env"),
                Workloads = [],
            });
        var off = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations);

        var refused = () => CreateController(off).RevealArtifacts(id, "env", CancellationToken.None);
        var plain = await CreateController(off).GetArtifacts(id, "env", CancellationToken.None);

        (await refused.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(Reeve.Application.Configuration.CapabilitySwitches.WorkloadOperations.Capability);
        plain.Should().BeOfType<OkObjectResult>();
        await artifactService.DidNotReceive().RenderAsync(id, Arg.Any<WorkloadArtifactFormatId>(), true, Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetArtifacts_plain_render_does_not_require_approve()
    {
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("compose"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = WorkloadArtifactFormatId.Parse("compose"),
                Workloads = [],
            });

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        await authorizationService.DidNotReceive().AuthorizeAsync(
            Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<object?>(), PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public async Task GetArtifacts_unknown_format_is_400_and_never_renders()
    {
        var result = await CreateController().GetArtifacts(Guid.NewGuid(), "terraform", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        await artifactService.DidNotReceive().RenderAsync(
            Arg.Any<Guid>(), Arg.Any<WorkloadArtifactFormatId>(), Arg.Any<bool>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetArtifacts_a_host_refusal_is_the_400_with_the_source_s_reason()
    {
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("compose"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadArtifactRenderResult.HostRefused("externalGatewayUrl points at a cluster-internal address."));

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("externalGatewayUrl points at a cluster-internal address.");
    }

    [Fact]
    public async Task GetArtifacts_no_hand_applied_provider_is_the_400_with_the_reference_text_whatever_the_library_says()
    {
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("compose"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadArtifactRenderResult.NoHandAppliedProvider("library wording"));

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be(ArtifactGatewayUrl.NoHandAppliedProvider);
    }

    public static TheoryData<string?> InvalidManualUrls => new(null, "   ", "not a url", "wss://reeve.reeve.svc.cluster.local");

    [Theory]
    [MemberData(nameof(InvalidManualUrls))]
    public async Task GetArtifacts_an_invalid_manual_url_with_nothing_rendered_is_the_400_the_source_refuses_with(string? url)
    {
        gatewaySettings = GatewaySettingsDoubles.Reader(url);
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("compose"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = WorkloadArtifactFormatId.Parse("compose"),
                Workloads = [],
            });

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        var refusal = await HandAppliedRefusalAsync(gatewaySettings);
        refusal.Should().NotBeNullOrWhiteSpace("the source refuses this URL for a hand-applied render");
        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be(refusal);
    }

    [Fact]
    public async Task RevealArtifacts_a_revealed_render_is_delivered_when_the_url_is_cleared_after_the_source_accepted_it()
    {
        gatewaySettings = GatewaySettingsDoubles.Reader(manualExternalGatewayUrl: null);
        GrantApprove(true);
        var id = Guid.NewGuid();
        var compose = WorkloadArtifactFormatId.Parse("compose");
        artifactService.RenderAsync(id, compose, true, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = compose,
                SecretsRevealed = true,
                Workloads =
                [
                    new RenderedWorkloadArtifactItem
                    {
                        WorkloadId = "controller",
                        Artifact = new RenderedWorkloadArtifact { Format = compose, PrimaryContent = "REEVE_WORKLOAD_TOKEN: rwt_minted" },
                    },
                ],
            });

        var result = await CreateController().RevealArtifacts(id, "compose", CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadArtifactResponse>().Subject;
        body.TokenRevealed.Should().BeTrue();
        body.Workloads.Should().ContainSingle().Which.PrimaryContent.Should().Contain("rwt_minted");
    }

    [Fact]
    public async Task GetArtifacts_an_unknown_instance_under_an_invalid_url_is_still_404()
    {
        gatewaySettings = GatewaySettingsDoubles.Reader(manualExternalGatewayUrl: null);
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("kubernetes"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadArtifactRenderResult.NotFound("not found"));

        var result = await CreateController().GetArtifacts(id, "kubernetes", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task GetArtifacts_unknown_instance_maps_to_404()
    {
        var id = Guid.NewGuid();
        artifactService.RenderAsync(id, WorkloadArtifactFormatId.Parse("kubernetes"), false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadArtifactRenderResult.NotFound("not found"));

        var result = await CreateController().GetArtifacts(id, "kubernetes", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task GetArtifacts_the_proxy_note_is_on_each_rendered_item_and_on_none_that_failed()
    {
        var id = Guid.NewGuid();
        var compose = WorkloadArtifactFormatId.Parse("compose");
        RenderedWorkloadArtifactItem Rendered(string workloadId) => new()
        {
            WorkloadId = workloadId,
            Artifact = new RenderedWorkloadArtifact { Format = compose, PrimaryContent = "services: {}", Notes = ["chmod 600"] },
        };
        artifactService.RenderAsync(id, compose, false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = compose,
                Workloads =
                [
                    Rendered("controller"),
                    new RenderedWorkloadArtifactItem { WorkloadId = "bridge", Error = "render faulted" },
                    Rendered("sidecar"),
                ],
            });

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadArtifactResponse>().Subject;
        body.Workloads.Where(w => w.Error is null).Should().HaveCount(2)
            .And.AllSatisfy(w => w.Notes.Should().Equal("chmod 600", ArtifactGatewayUrl.ReverseProxyNote));
        body.Workloads.Should().ContainSingle(w => w.Error != null)
            .Which.Notes.Should().NotContain(ArtifactGatewayUrl.ReverseProxyNote);
    }

    [Theory]
    [InlineData("ws://gw.example:8080")]
    [InlineData("  wss://gw.example  ")]
    public async Task GetArtifacts_carries_the_stored_url_normalised_and_its_warnings_as_the_source_validates_it(string stored)
    {
        gatewaySettings = GatewaySettingsDoubles.Reader(manualExternalGatewayUrl: stored);
        var id = Guid.NewGuid();
        var compose = WorkloadArtifactFormatId.Parse("compose");
        artifactService.RenderAsync(id, compose, false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult { Outcome = WorkloadArtifactRenderOutcome.Success, Format = compose, Workloads = [] });

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        var verdict = ExternalGatewayUrlValidation.Validate(stored);
        var body = result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadArtifactResponse>().Subject;
        body.InstanceId.Should().Be(id);
        body.ExternalGatewayUrl.Should().Be(verdict.NormalizedUrl).And.NotBe(stored);
        body.ExternalGatewayUrlWarnings.Should().Equal(verdict.Warnings);
        body.TokenRevealed.Should().BeFalse();
    }

    [Fact]
    public async Task GetArtifacts_a_plain_ws_url_carries_the_tls_warning()
    {
        gatewaySettings = GatewaySettingsDoubles.Reader(manualExternalGatewayUrl: "ws://gw.example:8080");
        var id = Guid.NewGuid();
        var compose = WorkloadArtifactFormatId.Parse("compose");
        artifactService.RenderAsync(id, compose, false, Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadArtifactRenderResult { Outcome = WorkloadArtifactRenderOutcome.Success, Format = compose, Workloads = [] });

        var result = await CreateController().GetArtifacts(id, "compose", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadArtifactResponse>()
            .Which.ExternalGatewayUrlWarnings.Should().ContainSingle().Which.Should().Contain("wss://");
    }

    private static async Task<string?> HandAppliedRefusalAsync(IWorkloadGatewaySettingsReader reader)
    {
        var source = new ReeveWorkloadHostBootstrapSource(
            reader, GatewaySettingsDoubles.BaseUrls(), Options.Create(new TlsOptions()), new Reeve.Tests.Shared.FixedPluginPoolWorkloads(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>());
        var answer = await source.GetAsync(new WorkloadHostBootstrapRequest
        {
            InstanceId = Guid.NewGuid(),
            Provider = ManualProvider.Id,
            WorkloadName = "controller",
            Extensions = WorkloadExtensions.None,
            HealthMode = WorkloadHealthMode.Container,
            DeclaredKeys = new HashSet<string>(StringComparer.Ordinal),
            SecretName = "reeve-wl-secret",
            Audience = WorkloadBootstrapAudience.HandApplied,
        });
        return answer.Refusal;
    }

    [Fact]
    public async Task RotateToken_without_workloads_approve_is_403_and_never_rotates()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        intentProvider.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        GrantApprove(false);

        var result = await CreateController().RotateToken(instance.Id, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await tokenService.DidNotReceive().RotateAsync(
            Arg.Any<Guid>(), Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotateToken_with_workloads_approve_returns_200_with_the_fresh_raw_token()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);
        intentProvider.GetActiveIntentIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Guid?)null);
        GrantApprove(true);
        var info = new WorkloadTokenInfo(Guid.NewGuid(), instance.Id, "rwt_abcd", Now, null, null, IsActive: true);
        tokenService.RotateAsync(instance.Id, Arg.Any<Guid?>(), null, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenMintResult("rwt_freshsecret", info));

        var result = await CreateController().RotateToken(instance.Id, CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadTokenRotateResponse>().Subject;
        body.RawToken.Should().Be("rwt_freshsecret");
        await tokenService.Received(1).RotateAsync(instance.Id, ActorUserId, null, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSessionDiagnostics_returns_the_read_model_and_a_curl_probe_with_the_token_placeholder()
    {
        var instance = Instance();
        repository.GetByIdAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(instance);

        var diag = WorkloadSessionDiagnostics.Create(instance.Id, Now);
        diag.RecordAttempt(WorkloadSessionAttemptState.SessionLive, "session registered", Now);
        diag.RecordDisconnect(WorkloadSessionDisconnectCause.HeartbeatTimeout, "no heartbeat", Now);
        sessionDiagnosticsReader.GetAsync(instance.Id, Arg.Any<CancellationToken>()).Returns(diag);

        gatewaySettings = GatewaySettingsDoubles.Reader("wss://gw.example/hubs/workloads");

        var result = await CreateController().GetSessionDiagnostics(instance.Id, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadSessionDiagnosticsResponse>().Subject;
        body.InstanceId.Should().Be(instance.Id);
        body.LastAttemptState.Should().Be("SessionLive");
        body.LastDisconnectCause.Should().Be("HeartbeatTimeout");
        body.CurlProbe.Should().Contain("<REEVE_WORKLOAD_TOKEN>", "the diagnostics endpoint never reveals the real token");
        body.CurlProbe.Should().NotContain("rwt_", "no live token is emitted by the diagnostics endpoint");
    }

    [Fact]
    public async Task GetSessionDiagnostics_unknown_instance_is_404()
    {
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((WorkloadInstance?)null);

        var result = await CreateController().GetSessionDiagnostics(Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }
}
