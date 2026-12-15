using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowImportRoundTripTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string ValidDefinition = "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}],\"edges\":[]}";

    private static WorkflowService CreateWorkflowService(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var blocks = new WorkflowBlockRegistry([], [], true);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    private static WorkflowExportDto Export(
        string name,
        string? mode = null,
        int? maxConcurrentRuns = null,
        int? maxQueuedRuns = null,
        string? overflowBehavior = null) => new(
        SchemaVersion: "1.0",
        ExportedAtUtc: Now,
        Name: name,
        Description: null,
        DefinitionJson: ValidDefinition,
        InputParametersJson: null,
        OutputParametersJson: null,
        ExecutionTimeoutSeconds: null,
        RetryPolicyJson: null,
        Mode: mode,
        MaxConcurrentRuns: maxConcurrentRuns,
        MaxQueuedRuns: maxQueuedRuns,
        OverflowBehavior: overflowBehavior);

    [Fact]
    public async Task Export_import_round_trip_preserves_definition_and_concurrency()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(Export_import_round_trip_preserves_definition_and_concurrency));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var service = CreateWorkflowService(db);

        var exported = Export(
            name: "Round Trip Workflow",
            mode: nameof(WorkflowMode.Restart),
            maxConcurrentRuns: 3,
            maxQueuedRuns: 25,
            overflowBehavior: nameof(WorkflowOverflowBehavior.Error));

        var request = new WorkflowImportRequest(
            Definition: exported,
            OverrideName: null,
            FolderId: null,
            DeviceIdMapping: null,
            RoomIdMapping: null);

        var response = (await service.ImportWorkflowAsync(userId, request)).Workflow;

        response.Mode.Should().Be(nameof(WorkflowMode.Restart), "the imported Mode must be applied, not defaulted to Single");
        response.MaxConcurrentRuns.Should().Be(3, "the imported MaxConcurrentRuns must be applied, not defaulted to 1");
        response.MaxQueuedRuns.Should().Be(25, "the imported MaxQueuedRuns must be applied, not defaulted to 10");
        response.OverflowBehavior.Should().Be(nameof(WorkflowOverflowBehavior.Error), "the imported OverflowBehavior must be applied, not defaulted to Drop");

        await using var verifyDb = await TestDbContextFactory.CreateAsync(
            nameof(Export_import_round_trip_preserves_definition_and_concurrency), ensureFresh: false);

        var persisted = await verifyDb.WorkflowStore().Workflows
            .Include(w => w.CurrentVersion)
            .SingleAsync(w => w.Id == response.Id);

        persisted.Mode.Should().Be(WorkflowMode.Restart);
        persisted.MaxConcurrentRuns.Should().Be(3);
        persisted.MaxQueuedRuns.Should().Be(25);
        persisted.OverflowBehavior.Should().Be(WorkflowOverflowBehavior.Error);

        System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(persisted.CurrentVersion!.DefinitionJson!),
                System.Text.Json.Nodes.JsonNode.Parse(ValidDefinition))
            .Should().BeTrue("the definition must round-trip unchanged, but was {0}", persisted.CurrentVersion!.DefinitionJson);

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Import_bundle_rejects_over_length_name()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(Import_bundle_rejects_over_length_name));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var service = CreateWorkflowService(db);

        var exported = Export(name: new string('X', 300));

        var request = new WorkflowImportRequest(
            Definition: exported,
            OverrideName: null,
            FolderId: null,
            DeviceIdMapping: null,
            RoomIdMapping: null);

        var act = async () => await service.ImportWorkflowAsync(userId, request);

        await act.Should().ThrowAsync<WorkflowValidationException>(
            "an over-length effective name must be a typed domain 400, not a silent truncate or a raw DB error");

        await using var verifyDb = await TestDbContextFactory.CreateAsync(
            nameof(Import_bundle_rejects_over_length_name), ensureFresh: false);
        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId))
            .Should().Be(0, "the rejected import must not leave a partial workflow behind");

        await db.DisposeAsync();
    }
}
