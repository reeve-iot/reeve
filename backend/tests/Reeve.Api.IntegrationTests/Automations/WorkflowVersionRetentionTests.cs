using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Hosting;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowVersionRetentionTests
{
    private const int RetentionDays = 365;

    private readonly RecordingLogger<ReeveWorkflow.History.WorkflowVersionRetentionService> log = new();
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowVersionRetentionTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Sweep_deletes_a_superseded_version_past_the_window()
    {
        var workflowId = await CreateWorkflowAsync();
        var aged = await SeedVersionAsync(workflowId, 2, factory.Clock.UtcNow.AddDays(-(RetentionDays + 1)));

        await BuildService().RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(aged)).Should().BeFalse("a superseded version past the window is what the sweep is for");
    }

    [Fact]
    public async Task Sweep_keeps_a_superseded_version_inside_the_window()
    {
        var workflowId = await CreateWorkflowAsync();
        var recent = await SeedVersionAsync(workflowId, 2, factory.Clock.UtcNow.AddDays(-(RetentionDays - 1)));

        await BuildService().RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(recent)).Should().BeTrue("a version inside the window is still one a rollback can reach");
    }

    [Fact]
    public async Task Sweep_keeps_a_version_a_run_still_references()
    {
        var workflowId = await CreateWorkflowAsync();
        var aged = await SeedVersionAsync(workflowId, 2, factory.Clock.UtcNow.AddDays(-(RetentionDays + 1)));
        await SeedRunAsync(workflowId, aged);

        await BuildService().RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(aged)).Should().BeTrue("a run still points at this version");
        (await RunCountAsync(workflowId)).Should().Be(1, "the run must survive its version surviving");
    }

    [Fact]
    public async Task Sweep_never_deletes_the_current_version()
    {
        var workflowId = await CreateWorkflowAsync();
        var current = await CurrentVersionIdAsync(workflowId);
        await AgeVersionAsync(current, factory.Clock.UtcNow.AddDays(-(RetentionDays * 3)));

        await BuildService().RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(current)).Should().BeTrue("deleting the current version would leave a workflow that cannot run");
    }

    [Fact]
    public async Task Sweep_keeps_the_newest_versions_beyond_the_window_rule()
    {
        var workflowId = await CreateWorkflowAsync();
        var inside = factory.Clock.UtcNow.AddDays(-1);
        var seeded = new List<Guid>();
        for (var versionNumber = 2; versionNumber <= 6; versionNumber++)
        {
            seeded.Add(await SeedVersionAsync(workflowId, versionNumber, inside));
        }

        await BuildService(maxVersionsPerWorkflow: 3).RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(seeded[4])).Should().BeTrue("version 6 is one of the newest three");
        (await ExistsAsync(seeded[3])).Should().BeTrue("version 5 is one of the newest three");
        (await ExistsAsync(seeded[2])).Should().BeTrue("version 4 is one of the newest three");
        (await ExistsAsync(seeded[1])).Should().BeFalse("version 3 is past the count the operator asked to keep");
        (await ExistsAsync(seeded[0])).Should().BeFalse("version 2 is past the count the operator asked to keep");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Sweep_keeps_the_newest_versions_when_the_configured_count_is_below_the_documented_range(
        int maxVersionsPerWorkflow)
    {
        var workflowId = await CreateWorkflowAsync();
        var inside = factory.Clock.UtcNow.AddHours(-1);
        var older = await SeedVersionAsync(workflowId, 2, inside);
        var newest = await SeedVersionAsync(workflowId, 3, inside);
        var current = await CurrentVersionIdAsync(workflowId);

        await BuildService(maxVersionsPerWorkflow).RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(current)).Should().BeTrue("the current version is never a candidate whatever the count says");
        (await ExistsAsync(newest)).Should().BeTrue("a count below the range clamps to one kept version, not none");
        (await ExistsAsync(older)).Should().BeFalse("keeping one is the clamp landing on the documented minimum");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public async Task Sweep_keeps_an_unaged_version_when_the_configured_window_is_below_the_documented_range(
        int retentionDays)
    {
        var workflowId = await CreateWorkflowAsync();
        var fresh = await SeedVersionAsync(workflowId, 2, factory.Clock.UtcNow.AddHours(-1));
        var current = await CurrentVersionIdAsync(workflowId);

        await BuildService(retentionDays: retentionDays).RunCleanupTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await ExistsAsync(current)).Should().BeTrue("the current version is never a candidate whatever the window says");
        (await ExistsAsync(fresh)).Should().BeTrue("an hour-old version has not aged out of any window the range allows");
    }

    private ReeveWorkflow.History.WorkflowVersionRetentionService BuildService(
        int maxVersionsPerWorkflow = 50, int retentionDays = RetentionDays)
        => new(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ReeveWorkflow.History.WorkflowRetentionOptions
            {
                Versions = new ReeveWorkflow.History.WorkflowVersionRetentionOptions
                {
                    MaxVersionsPerWorkflow = maxVersionsPerWorkflow,
                    RetentionDays = retentionDays
                }
            }),
            factory.Services.GetRequiredService<ReeveWorkflowClock>(),
            new SingleReplicaLeaderGate(),
            log);

    private async Task<Guid> CreateWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var definition = """{"nodes":[{"id":"in1","blockTypeId":"WorkflowInput","configuration":{},"position":{"x":0,"y":0}},{"id":"n1","blockTypeId":"Math","configuration":{"A":1,"B":2,"Op":"Add"},"position":{"x":0,"y":0}}],"edges":[{"id":"c0","sourceNodeId":"in1","targetNodeId":"n1","mappings":{}}]}""";
        var response = await client.PostAsJsonAsync(
            "/api/workflows",
            new CreateWorkflowRequest("Version Retention Test WF", null, SeededWorkflow.WellFormed(definition), null, null));
        response.EnsureSuccessStatusCode();
        var workflow = await response.Content.ReadCreatedWorkflowAsync();
        return workflow!.Id;
    }

    private async Task<Guid> SeedVersionAsync(Guid workflowId, int versionNumber, DateTimeOffset createdAt)
    {
        var id = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var creator = await db.WorkflowStore().WorkflowVersions
            .Where(v => v.WorkflowId == workflowId)
            .Select(v => v.CreatedByUserId)
            .FirstAsync();
        db.WorkflowStore().WorkflowVersions.Add(new WorkflowVersion(
            id, workflowId, versionNumber, SeededWorkflow.StartOnly, null, null,
            creator, createdAt, "seeded", isPublished: true, publishedAtUtc: createdAt));
        await db.SaveBothAsync();
        return id;
    }

    private async Task SeedRunAsync(Guid workflowId, Guid versionId)
    {
        var start = factory.Clock.UtcNow.AddDays(-(RetentionDays + 1));
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflowId, versionId, null, WorkflowExecutionStatus.Succeeded, start);
        log.Complete(WorkflowExecutionStatus.Succeeded, start.AddMinutes(1));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();
    }

    private async Task<Guid> CurrentVersionIdAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return (await db.WorkflowStore().Workflows.Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersionId)
            .FirstAsync())!.Value;
    }

    private async Task AgeVersionAsync(Guid versionId, DateTimeOffset createdAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.WorkflowStore().WorkflowVersions
            .Where(v => v.Id == versionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.CreatedAtUtc, createdAt));
    }

    private async Task<bool> ExistsAsync(Guid versionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowVersions.AnyAsync(v => v.Id == versionId);
    }

    private async Task<int> RunCountAsync(Guid workflowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.CountAsync(l => l.WorkflowId == workflowId);
    }
}
