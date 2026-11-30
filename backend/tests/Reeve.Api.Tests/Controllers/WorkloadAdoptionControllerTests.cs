using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Core.Adoption;
using Reeve.Workloads.Providers.Kubernetes;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadAdoptionControllerTests
{
    private static readonly Guid ActorId = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public void Detect_requires_integrations_manage()
    {
        PolicyOn(nameof(WorkloadAdoptionController.Detect))
            .Should().Be(PermissionCodes.IntegrationsManage);
    }

    [Fact]
    public void Adopt_requires_workloads_approve()
    {
        PolicyOn(nameof(WorkloadAdoptionController.Adopt))
            .Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public async Task Adopt_is_refused_and_detects_nothing_while_privileged_install_is_switched_off()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        var controller = CreateController(service, capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PrivilegedInstall));

        var act = () => controller.Adopt("any-label", new AdoptWorkloadRequest(), CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("privileged-install");
        await service.DidNotReceiveWithAnyArgs().DetectAsync(default);
        await service.DidNotReceiveWithAnyArgs().AdoptAsync(default!, default!, default);
    }

    [Fact]
    public async Task Detect_still_answers_while_privileged_install_is_switched_off()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AdoptionCandidate>());
        var controller = CreateController(service, capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PrivilegedInstall));

        var result = await controller.Detect(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadAdoptionController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Detect_returns_200_with_the_candidates()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        var candidates = new[]
        {
            new AdoptionCandidate
            {
                InstanceLabel = "aaaaaaaa-1111-2222-3333-444444444444",
                Class = AdoptionClass.ForeignInstallation,
                InstallationLabel = "install-previous",
                Resources = [],
            },
        };
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(candidates);
        var controller = CreateController(service);

        var result = await controller.Detect(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<IEnumerable<AdoptionCandidate>>();
    }

    [Fact]
    public async Task Adopt_returns_200_when_adopted()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        const string instance = "aaaaaaaa-1111-2222-3333-444444444444";
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AdoptionCandidate
            {
                InstanceLabel = instance,
                Class = AdoptionClass.ForeignInstallation,
                Resources = [],
            },
        });
        service.AdoptAsync(Arg.Any<AdoptionCandidate>(), Arg.Any<AdoptionEvidence>(), Arg.Any<CancellationToken>())
            .Returns(new AdoptionResult { Outcome = AdoptionOutcome.Adopted, AdoptedObjectNames = ["reeve-wl-matter"] });
        var controller = CreateController(service);

        var result = await controller.Adopt(instance, new AdoptWorkloadRequest(), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Adopt_returns_404_when_the_candidate_is_not_detected()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AdoptionCandidate>());
        var controller = CreateController(service);

        var result = await controller.Adopt("no-such-instance", new AdoptWorkloadRequest(), CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Adopt_returns_400_when_evidence_is_not_verified()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        const string instance = "aaaaaaaa-1111-2222-3333-444444444444";
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AdoptionCandidate { InstanceLabel = instance, Class = AdoptionClass.ManualManaged, Resources = [] },
        });
        service.AdoptAsync(Arg.Any<AdoptionCandidate>(), Arg.Any<AdoptionEvidence>(), Arg.Any<CancellationToken>())
            .Returns(new AdoptionResult
            {
                Outcome = AdoptionOutcome.EvidenceNotVerified,
                Failures = ["image ref mismatch"],
            });
        var controller = CreateController(service);

        var result = await controller.Adopt(instance, new AdoptWorkloadRequest(), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Adopt_returns_409_when_provider_unreachable()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        const string instance = "aaaaaaaa-1111-2222-3333-444444444444";
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AdoptionCandidate { InstanceLabel = instance, Class = AdoptionClass.ManualManaged, Resources = [] },
        });
        service.AdoptAsync(Arg.Any<AdoptionCandidate>(), Arg.Any<AdoptionEvidence>(), Arg.Any<CancellationToken>())
            .Returns(new AdoptionResult { Outcome = AdoptionOutcome.ProviderUnreachable, Message = "unreachable" });
        var controller = CreateController(service);

        var result = await controller.Adopt(instance, new AdoptWorkloadRequest(), CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public async Task Adopt_is_refused_while_a_provider_switch_is_pending_and_adopts_nothing()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        var gate = Substitute.For<IWorkloadProviderSwitchGate>();
        gate.EnsureNoneAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(
            new WorkloadProviderSwitchPendingException(new WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null))));
        var controller = CreateController(service, gate);

        var act = () => controller.Adopt("aaaaaaaa-1111-2222-3333-444444444444", new AdoptWorkloadRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<WorkloadProviderSwitchPendingException>();
        await service.DidNotReceiveWithAnyArgs().AdoptAsync(default!, default!, default);
    }

    [Fact]
    public async Task Detect_is_never_held_by_a_pending_provider_switch()
    {
        var service = Substitute.For<IWorkloadAdoptionService>();
        service.DetectAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AdoptionCandidate>());
        var gate = Substitute.For<IWorkloadProviderSwitchGate>();
        gate.EnsureNoneAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(
            new WorkloadProviderSwitchPendingException(new WorkloadProviderSwitchPending("kubernetes", "docker", null, null, null))));

        var result = await CreateController(service, gate).Detect(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    private static string? PolicyOn(string methodName)
    {
        var method = typeof(WorkloadAdoptionController).GetMethod(methodName)
            ?? throw new InvalidOperationException($"No action named {methodName}.");
        return method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).Select(a => a.Policy).SingleOrDefault();
    }

    private static WorkloadAdoptionController CreateController(
        IWorkloadAdoptionService service, IWorkloadProviderSwitchGate? switchGate = null,
        Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new WorkloadAdoptionController(service, switchGate ?? Substitute.For<IWorkloadProviderSwitchGate>(), capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
