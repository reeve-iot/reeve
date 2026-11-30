using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadSelfDiscoveryIngestControllerTests
{
    private readonly IWorkloadSelfConfigService selfConfigService = Substitute.For<IWorkloadSelfConfigService>();
    private readonly IWorkloadSelfDiscoveryIngestService ingestService =
        Substitute.For<IWorkloadSelfDiscoveryIngestService>();

    private WorkloadSelfController CreateController(Guid? instanceIdClaim)
    {
        var controller = new WorkloadSelfController(selfConfigService, ingestService);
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

    private static DiscoveryCandidateEnvelope Candidate(string identifier = "usb:1234:5678:serial") => new(
        Type: "usb",
        Identifier: identifier,
        Metadata: new Dictionary<string, object?> { ["vendor"] = "1234" },
        ObservedAtUtc: DateTimeOffset.UnixEpoch);

    private static HardwareInventoryEnvelope Inventory(string path = "/dev/serial/by-id/usb-adapter-A") => new(
        NodeName: "node-1",
        DeviceKind: "usb-serial",
        DevicePath: path,
        Label: "CP2102",
        Attributes: new Dictionary<string, object?> { ["vendor"] = "10c4" },
        ObservedAtUtc: DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task PostDiscoveryCandidates_success_maps_to_204_and_invokes_the_service_with_the_claim_instance()
    {
        var instanceId = Guid.NewGuid();
        ingestService.IngestCandidatesAsync(instanceId, Arg.Any<IReadOnlyList<DiscoveryCandidateEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfIngestOutcome.Success);
        var batch = new List<DiscoveryCandidateEnvelope> { Candidate() };

        var result = await CreateController(instanceId).PostDiscoveryCandidates(batch, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await ingestService.Received(1).IngestCandidatesAsync(
            instanceId, Arg.Is<IReadOnlyList<DiscoveryCandidateEnvelope>>(c => c.Count == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostDiscoveryCandidates_not_consented_maps_to_403()
    {
        var instanceId = Guid.NewGuid();
        ingestService.IngestCandidatesAsync(instanceId, Arg.Any<IReadOnlyList<DiscoveryCandidateEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfIngestOutcome.NotConsented);

        var result = await CreateController(instanceId)
            .PostDiscoveryCandidates(new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task PostDiscoveryCandidates_not_found_maps_to_404()
    {
        var instanceId = Guid.NewGuid();
        ingestService.IngestCandidatesAsync(instanceId, Arg.Any<IReadOnlyList<DiscoveryCandidateEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfIngestOutcome.NotFound);

        var result = await CreateController(instanceId)
            .PostDiscoveryCandidates(new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task PostDiscoveryCandidates_without_instance_claim_is_denied_403_and_never_calls_the_service()
    {
        var result = await CreateController(instanceIdClaim: null)
            .PostDiscoveryCandidates(new List<DiscoveryCandidateEnvelope> { Candidate() }, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await ingestService.DidNotReceive().IngestCandidatesAsync(
            Arg.Any<Guid>(), Arg.Any<IReadOnlyList<DiscoveryCandidateEnvelope>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostDiscoveryCandidates_over_the_batch_cap_is_rejected_400_before_the_service()
    {
        var instanceId = Guid.NewGuid();
        var batch = Enumerable.Range(0, 1001).Select(i => Candidate($"usb:{i}")).ToList();

        var result = await CreateController(instanceId).PostDiscoveryCandidates(batch, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        await ingestService.DidNotReceive().IngestCandidatesAsync(
            Arg.Any<Guid>(), Arg.Any<IReadOnlyList<DiscoveryCandidateEnvelope>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostHardwareInventory_success_maps_to_204_and_invokes_the_service_with_the_claim_instance()
    {
        var instanceId = Guid.NewGuid();
        ingestService.IngestInventoryAsync(instanceId, Arg.Any<IReadOnlyList<HardwareInventoryEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfIngestOutcome.Success);

        var result = await CreateController(instanceId)
            .PostHardwareInventory(new List<HardwareInventoryEnvelope> { Inventory() }, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await ingestService.Received(1).IngestInventoryAsync(
            instanceId, Arg.Is<IReadOnlyList<HardwareInventoryEnvelope>>(c => c.Count == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostHardwareInventory_not_consented_maps_to_403()
    {
        var instanceId = Guid.NewGuid();
        ingestService.IngestInventoryAsync(instanceId, Arg.Any<IReadOnlyList<HardwareInventoryEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadSelfIngestOutcome.NotConsented);

        var result = await CreateController(instanceId)
            .PostHardwareInventory(new List<HardwareInventoryEnvelope> { Inventory() }, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task PostHardwareInventory_without_instance_claim_is_denied_403_and_never_calls_the_service()
    {
        var result = await CreateController(instanceIdClaim: null)
            .PostHardwareInventory(new List<HardwareInventoryEnvelope> { Inventory() }, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await ingestService.DidNotReceive().IngestInventoryAsync(
            Arg.Any<Guid>(), Arg.Any<IReadOnlyList<HardwareInventoryEnvelope>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostHardwareInventory_over_the_batch_cap_is_rejected_400_before_the_service()
    {
        var instanceId = Guid.NewGuid();
        var batch = Enumerable.Range(0, 1001).Select(i => Inventory($"/dev/serial/by-id/usb-{i}")).ToList();

        var result = await CreateController(instanceId).PostHardwareInventory(batch, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        await ingestService.DidNotReceive().IngestInventoryAsync(
            Arg.Any<Guid>(), Arg.Any<IReadOnlyList<HardwareInventoryEnvelope>>(), Arg.Any<CancellationToken>());
    }
}
