using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orleans;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DiscoveryControllerScanTests : IDisposable
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IMaintenanceGrain maintenance = Substitute.For<IMaintenanceGrain>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

    public DiscoveryControllerScanTests()
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        cluster.Grains.Returns(grains);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_finished_scan_answers_when_it_ended_and_how_many_devices_it_saw()
    {
        maintenance.RunNowAsync("discovery-scan").Returns(new StepRun.Completed("3 devices seen"));

        var result = await Controller().TriggerScan(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().Be(new DiscoveryScanResponse(Now, 3));
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "discovery.scan.triggered" && entry.ActorUserId == UserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_scan_answers_502_with_the_reason()
    {
        maintenance.RunNowAsync("discovery-scan").Returns(new StepRun.Failed("No discovery provider answered."));

        var result = await Controller().TriggerScan(CancellationToken.None);

        Problem(result).Detail.Should().Be("No discovery provider answered.");
    }

    [Fact]
    public async Task A_backend_that_does_not_know_the_scan_yet_answers_502()
    {
        maintenance.RunNowAsync("discovery-scan").Returns(new StepRun.UnknownStep());

        Problem(await Controller().TriggerScan(CancellationToken.None)).Detail.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_replica_without_a_silo_refuses_the_scan_and_audits_nothing()
    {
        cluster.Grains.Returns(_ => throw new WorkflowHostStartingException("still starting"));

        var scan = () => Controller().TriggerScan(CancellationToken.None);

        await scan.Should().ThrowAsync<WorkflowHostStartingException>();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_user_without_the_permission_starts_no_scan()
    {
        var result = await Controller(permission: "devices.read").TriggerScan(CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await maintenance.DidNotReceiveWithAnyArgs().RunNowAsync(default!);
    }

    private static ProblemDetails Problem(ActionResult<DiscoveryScanResponse> result)
    {
        var answer = result.Result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        return answer.Value.Should().BeOfType<ProblemDetails>().Subject;
    }

    private DiscoveryController Controller(string permission = PermissionCodes.IntegrationsManage)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new DiscoveryController(
            db,
            cluster,
            audit,
            clock,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            Substitute.For<IObjectStorage>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, UserId.ToString()), new Claim(AuthenticationConstants.PermissionsClaim, permission)],
                        "test")),
                },
            },
        };
    }
}
