using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class WorkloadAutoUpdateParkStoreTests : IDisposable
{
    private readonly ReeveDbContext db;
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid repositoryId = Guid.NewGuid();
    private readonly string pluginTypeId = $"parked-reader-{Guid.NewGuid():N}";
    private static readonly DateTimeOffset Now = new(2026, 7, 8, 10, 0, 0, TimeSpan.Zero);

    public WorkloadAutoUpdateParkStoreTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task AParkStillAheadOfTheInstall_IsReported()
    {
        await SeedAsync(installedVersion: "2.53.0", parkedVersion: "2.65.0");

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().NotBeNull();
        snapshot!.PendingApprovalVersion.Should().Be("2.65.0");
        snapshot.ModuleInstanceId.Should().Be(instanceId);
        snapshot.ParkReasons.Should().Equal("security_escalation");
        snapshot.DetectedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task AParkTheInstallHasOvertaken_IsNotReported()
    {
        await SeedAsync(installedVersion: "2.65.0", parkedVersion: "2.53.0");

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().BeNull();
    }

    [Fact]
    public async Task AParkEqualToTheInstall_IsNotReported()
    {
        await SeedAsync(installedVersion: "2.65.0", parkedVersion: "2.65.0");

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().BeNull();
    }

    [Fact]
    public async Task NoInstalledVersionToCompareAgainst_ReportsThePark()
    {
        await SeedAsync(installedVersion: null, parkedVersion: "2.53.0");

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().NotBeNull();
    }

    [Fact]
    public async Task AnUnparseableInstalledVersion_ReportsThePark()
    {
        await SeedAsync(installedVersion: "nightly", parkedVersion: "2.53.0");

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().NotBeNull();
    }

    [Fact]
    public async Task NoGrantForThePluginType_ReportsThePark()
    {
        await SeedAsync(installedVersion: "2.65.0", parkedVersion: "2.53.0", withGrant: false);

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().NotBeNull();
    }

    [Fact]
    public async Task NoParkAtAll_ReadsBackNull()
    {
        await SeedAsync(installedVersion: "2.53.0", parkedVersion: null);

        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);

        snapshot.Should().BeNull();
    }

    [Fact]
    public async Task Park_WritesTheReasonsAsTheAnomalyObjectsTheMarketplaceReads()
    {
        await SeedAsync(installedVersion: "2.53.0", parkedVersion: null);

        var outcome = await Store().ParkAsync(pluginTypeId.ToUpperInvariant(), "2.65.0", Reasons(), CancellationToken.None);

        outcome.Should().Be(WorkloadAutoUpdateParkOutcome.Parked);
        var sub = await db.PluginAutoUpdateSubscriptions.SingleAsync();
        sub.PendingApprovalVersion.Should().Be("2.65.0");
        sub.PendingApprovalDetectedUtc.Should().Be(Now);
        sub.PendingApprovalAnomaliesJson.Should().Be(
            "[{\"Code\":\"workload_security_escalation\",\"Severity\":\"critical\",\"Previous\":null,\"Candidate\":\"escalates\"},"
            + "{\"Code\":\"workload_new_required_parameters\",\"Severity\":\"warning\",\"Previous\":null,\"Candidate\":\"needs a value\"}]");
        (await Store().GetParkedAsync(instanceId, CancellationToken.None))!.ParkReasons
            .Should().Equal("workload_security_escalation", "workload_new_required_parameters");
    }

    [Fact]
    public async Task Park_WithNoSubscription_WritesNothing()
    {
        var outcome = await Store().ParkAsync(pluginTypeId, "2.65.0", Reasons(), CancellationToken.None);

        outcome.Should().Be(WorkloadAutoUpdateParkOutcome.NoSubscription);
        (await db.PluginAutoUpdateSubscriptions.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(DeploymentParkReasonKind.SecurityEscalation, "workload_security_escalation", PluginAnomalySeverity.Critical)]
    [InlineData(DeploymentParkReasonKind.ProtocolFloorRaise, "workload_protocol_floor_raise", PluginAnomalySeverity.Critical)]
    [InlineData(DeploymentParkReasonKind.UnparseableProtocol, "workload_unparseable_protocol", PluginAnomalySeverity.Warning)]
    [InlineData(DeploymentParkReasonKind.NewRequiredParameters, "workload_new_required_parameters", PluginAnomalySeverity.Warning)]
    [InlineData(DeploymentParkReasonKind.WorkloadAdded, "workload_added", PluginAnomalySeverity.Warning)]
    [InlineData(DeploymentParkReasonKind.ApiSchemaChange, "workload_api_schema_change", PluginAnomalySeverity.Warning)]
    [InlineData(DeploymentParkReasonKind.UnparseableApiSchema, "workload_unparseable_api_schema", PluginAnomalySeverity.Warning)]
    public void EveryReasonKind_HasItsOwnCodeAndSeverity(DeploymentParkReasonKind kind, string code, string severity)
    {
        var json = WorkloadAutoUpdateParkStore.SerializeReasons([Reason(kind, "d")]);

        json.Should().Contain($"\"Code\":\"{code}\"").And.Contain($"\"Severity\":\"{severity}\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"Code\":\"x\"}")]
    [InlineData("not json")]
    public void UnreadableReasons_ParseToNoCodes(string? json)
        => WorkloadAutoUpdateParkStore.ParseCodes(json).Should().BeEmpty();

    [Fact]
    public void Codes_AreReadFromObjectsAndStrings_AndBlanksAreDropped()
        => WorkloadAutoUpdateParkStore.ParseCodes("[{\"Code\":\"a\"},\"b\",{\"Code\":\" \"},{\"Other\":1},3]")
            .Should().Equal("a", "b");

    [Fact]
    public async Task Park_AtTheVersionAlreadyParked_RefreshesItsReasonsAndKeepsWhenItWasFirstSeen()
    {
        await SeedAsync(installedVersion: "2.53.0", parkedVersion: "2.65.0");

        var outcome = await Store(Now.AddHours(6)).ParkAsync(pluginTypeId, "2.65.0", Reasons(), CancellationToken.None);

        outcome.Should().Be(WorkloadAutoUpdateParkOutcome.AlreadyParked);
        var snapshot = await Store().GetParkedAsync(instanceId, CancellationToken.None);
        snapshot!.ParkReasons.Should().Equal("workload_security_escalation", "workload_new_required_parameters");
        snapshot.DetectedAtUtc.Should().Be(Now);
    }

    private WorkloadAutoUpdateParkStore Store(DateTimeOffset? now = null) => new(db, new FixedClock(now ?? Now));

    private static IReadOnlyList<DeploymentParkReason> Reasons() =>
    [
        Reason(DeploymentParkReasonKind.SecurityEscalation, "escalates"),
        Reason(DeploymentParkReasonKind.NewRequiredParameters, "needs a value"),
    ];

    private static DeploymentParkReason Reason(DeploymentParkReasonKind kind, string detail)
        => new() { Kind = kind, Detail = detail, Fields = [] };

    private sealed class FixedClock(DateTimeOffset now) : Reeve.Application.Abstractions.ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private async Task SeedAsync(string? installedVersion, string? parkedVersion, bool withGrant = true)
    {
        db.PluginInstances.Add(new PluginInstance(instanceId, pluginTypeId, "Parked Reader Instance", false, Now));

        if (withGrant)
        {
            db.PluginGrants.Add(new PluginGrant(
                repositoryId, pluginTypeId,
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
                Now, installedVersion: installedVersion));
        }

        var sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), pluginTypeId, repositoryId,
            installedVersion ?? "0.0.1", PluginAutoUpdateMode.None, Now);
        if (parkedVersion is not null)
        {
            sub.SetPendingApproval(parkedVersion, "[\"security_escalation\"]", Now);
        }

        db.PluginAutoUpdateSubscriptions.Add(sub);
        await db.SaveChangesAsync();
    }
}
