using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Preview;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadInstallPreviewControllerTests
{
    private static readonly Guid RepoId = Guid.NewGuid();
    private const string Version = "1.2.3";

    private readonly IWorkloadInstallPreviewService previewService = Substitute.For<IWorkloadInstallPreviewService>();

    private WorkloadInstallPreviewController CreateController()
    {
        var controller = new WorkloadInstallPreviewController(previewService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        return controller;
    }

    [Fact]
    public void Controller_is_gated_on_the_integrations_manage_policy()
    {
        var policies = typeof(WorkloadInstallPreviewController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void No_action_relaxes_the_gate_with_allow_anonymous_or_a_weaker_policy()
    {
        var actions = typeof(WorkloadInstallPreviewController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        actions.SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false)).Should().BeEmpty();

        actions
            .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(inherit: false))
            .Select(a => a.Policy)
            .Where(p => p is not null && p != PermissionCodes.IntegrationsManage)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Consent_delegates_to_the_service_and_returns_200_with_the_projection()
    {
        var parameters = new Dictionary<string, string?> { ["serialPath"] = "/dev/ttyUSB0" };
        previewService.GetConsentPreviewAsync(RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse
            {
                Ok = true,
                RepositoryId = RepoId,
                Version = Version,
                RequiresApprove = true,
                Workloads =
                [
                    new WorkloadConsentProjection
                    {
                        WorkloadId = "radio",
                        ImageRef = "ghcr.io/acme/radio",
                        RegistryHost = "ghcr.io",
                        CrossRegistry = false,
                        RequiresApprove = true,
                    },
                ],
            });

        var result = await CreateController().Consent(
            new WorkloadInstallPreviewRequest { RepositoryId = RepoId, Version = Version, Parameters = parameters },
            CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadConsentPreviewResponse>().Subject;
        body.Ok.Should().BeTrue();
        body.RequiresApprove.Should().BeTrue();
        body.Workloads.Should().ContainSingle().Which.WorkloadId.Should().Be("radio");
        await previewService.Received(1).GetConsentPreviewAsync(RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consent_blocked_result_is_still_200_with_ok_false()
    {
        previewService.GetConsentPreviewAsync(RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadConsentPreviewResponse.Blocked("nope", RepoId, Version));

        var result = await CreateController().Consent(
            new WorkloadInstallPreviewRequest { RepositoryId = RepoId, Version = Version }, CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadConsentPreviewResponse>().Subject;
        body.Ok.Should().BeFalse("a blocked preview is a valid preview state, not an HTTP error");
    }

    [Fact]
    public async Task Consent_missing_repository_or_version_is_400_and_never_calls_the_service()
    {
        var result = await CreateController().Consent(
            new WorkloadInstallPreviewRequest { RepositoryId = Guid.Empty, Version = "" }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await previewService.DidNotReceive().GetConsentPreviewAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consent_forwards_the_requested_provider_to_the_service()
    {
        previewService.GetConsentPreviewAsync(
                RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(),
                Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse
            {
                Ok = true,
                RepositoryId = RepoId,
                Version = Version,
                Provider = DockerProvider.Id,
                RequiresApprove = false,
            });

        var result = await CreateController().Consent(
            new WorkloadInstallPreviewRequest
            {
                RepositoryId = RepoId,
                Version = Version,
                Provider = DockerProvider.Id,
            },
            CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await previewService.Received(1).GetConsentPreviewAsync(
            RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), DockerProvider.Id,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Consent_forwards_an_ABSENT_provider_as_absent_rather_than_defaulting_it()
    {
        previewService.GetConsentPreviewAsync(
                RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(),
                Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse
            {
                Ok = true, RepositoryId = RepoId, Version = Version, RequiresApprove = false,
            });

        await CreateController().Consent(
            new WorkloadInstallPreviewRequest { RepositoryId = RepoId, Version = Version },
            CancellationToken.None);

        await previewService.Received(1).GetConsentPreviewAsync(
            RepoId, Version, Arg.Any<IReadOnlyDictionary<string, string?>?>(), (WorkloadProviderId?)null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preflight_delegates_to_the_service_and_returns_200_with_the_projection()
    {
        previewService.GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadPreflightPreviewResponse
            {
                Ok = true,
                Provider = KubernetesProvider.Id,
                AllPassed = false,
                HasBlockingError = true,
                Workloads =
                [
                    new WorkloadPreflightProjection
                    {
                        WorkloadId = "radio",
                        HasBlockingError = true,
                        Checks = [ new WorkloadPreflightCheckDto { Id = "psa-baseline", Severity = "error", Passed = false, Message = "baseline" } ],
                    },
                ],
            });

        var result = await CreateController().Preflight(
            new WorkloadPreflightPreviewRequest { RepositoryId = RepoId, Version = Version, Provider = KubernetesProvider.Id },
            CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadPreflightPreviewResponse>().Subject;
        body.Ok.Should().BeTrue();
        body.Provider.Should().Be(KubernetesProvider.Id);
        body.HasBlockingError.Should().BeTrue();
        await previewService.Received(1).GetPreflightAsync(RepoId, Version, KubernetesProvider.Id, Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Preflight_missing_repository_or_version_is_400_and_never_calls_the_service()
    {
        var result = await CreateController().Preflight(
            new WorkloadPreflightPreviewRequest { RepositoryId = Guid.Empty, Version = "", Provider = KubernetesProvider.Id },
            CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        await previewService.DidNotReceive().GetPreflightAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<WorkloadProviderId>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>());
    }
}
