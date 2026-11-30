using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkloadSelfControllerTests
{
    private readonly IWorkloadSelfConfigService selfConfigService = Substitute.For<IWorkloadSelfConfigService>();
    private readonly IWorkloadSelfDiscoveryIngestService discoveryIngestService =
        Substitute.For<IWorkloadSelfDiscoveryIngestService>();

    private WorkloadSelfController CreateController(Guid? instanceIdClaim)
    {
        var controller = new WorkloadSelfController(selfConfigService, discoveryIngestService);
        var claims = new List<Claim>
        {
            new(AuthenticationConstants.TokenTypeClaim, WorkloadRestAuthenticationDefaults.TokenType),
        };
        if (instanceIdClaim is { } id)
        {
            claims.Add(new Claim(WorkloadRestClaims.InstanceIdClaim, id.ToString()));
        }

        var identity = new ClaimsIdentity(claims, authenticationType: "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
        };
        return controller;
    }

    private static WorkloadSelfResponse Projection(Guid instanceId) => new()
    {
        InstanceId = instanceId,
        ModuleId = "acme.zwave",
        WorkloadId = "controller",
        SpecHash = "hash",
        AppVersion = "1.2.3",
        GatewayUrl = "ws://gw",
        BackendBaseUrl = "ws://gw",
        Parameters = new Dictionary<string, string?> { ["logLevel"] = "debug" },
        SiblingWorkloadHosts = new Dictionary<string, string>(),
    };

    [Fact]
    public void Controller_is_gated_on_the_workload_rest_self_policy_and_scheme()
    {
        var attribute = typeof(WorkloadSelfController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Should().ContainSingle().Subject;

        attribute.Policy.Should().Be(WorkloadRestAuthenticationDefaults.WorkloadRestSelfPolicy);
        attribute.AuthenticationSchemes.Should().Be(
            WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName);
    }

    [Fact]
    public void No_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(WorkloadSelfController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public void The_self_action_has_no_instance_id_parameter()
    {
        var method = typeof(WorkloadSelfController).GetMethod(nameof(WorkloadSelfController.GetSelf))!;
        method.GetParameters()
            .Where(p => p.ParameterType == typeof(Guid) || p.ParameterType == typeof(Guid?))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task GetSelf_reads_the_instance_id_from_the_principal_claim_only()
    {
        var instanceId = Guid.NewGuid();
        selfConfigService.GetSelfAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfConfigResult.Success(Projection(instanceId)));

        var result = await CreateController(instanceIdClaim: instanceId).GetSelf(CancellationToken.None);

        await selfConfigService.Received(1).GetSelfAsync(instanceId, Arg.Any<CancellationToken>());
        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadSelfResponse>().Subject;
        body.InstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task Principal_without_the_instance_id_claim_is_denied_403()
    {
        var result = await CreateController(instanceIdClaim: null).GetSelf(CancellationToken.None);

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await selfConfigService.DidNotReceive().GetSelfAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Success_maps_to_200_with_the_projection()
    {
        var instanceId = Guid.NewGuid();
        selfConfigService.GetSelfAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfConfigResult.Success(Projection(instanceId)));

        var result = await CreateController(instanceIdClaim: instanceId).GetSelf(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<WorkloadSelfResponse>();
    }

    [Fact]
    public async Task NotConsented_maps_to_403_not_401()
    {
        var instanceId = Guid.NewGuid();
        selfConfigService.GetSelfAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfConfigResult.NotConsented());

        var result = await CreateController(instanceIdClaim: instanceId).GetSelf(CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task NotFound_maps_to_404()
    {
        var instanceId = Guid.NewGuid();
        selfConfigService.GetSelfAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfConfigResult.NotFound());

        var result = await CreateController(instanceIdClaim: instanceId).GetSelf(CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundObjectResult>();
    }
}
