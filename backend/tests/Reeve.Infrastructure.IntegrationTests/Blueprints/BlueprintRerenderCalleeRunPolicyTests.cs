#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Machine;
using Xunit;
using Updates = Reeve.Infrastructure.IntegrationTests.Blueprints.BlueprintRepositoryServiceUpdateRepairTests;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRerenderCalleeRunPolicyTests
{
    private static Guid Owner => Updates.OwnerUserId;

    [Theory]
    [InlineData(60, null)]
    [InlineData(null, """{"maxAttempts":3}""")]
    public async Task An_update_that_brings_a_call_to_a_workflow_with_a_run_policy_is_refused_and_changes_nothing(int? timeout, string? retry)
    {
        using var rig = await Rig.InstallAsync($"rerender-callee-new-{timeout}", calls: false);
        await rig.SetCalleePolicyAsync(timeout, retry);
        await rig.OfferAsync(calls: true);

        var act = async () => await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await act.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
        (await rig.VersionCountAsync()).Should().Be(1);
        (await rig.InstalledVersionAsync()).Should().Be("1.0.0");
    }

    [Fact]
    public async Task An_update_of_a_workflow_that_already_calls_a_policy_bearing_workflow_passes()
    {
        using var rig = await Rig.InstallAsync("rerender-callee-kept", calls: true);
        await rig.SetCalleePolicyAsync(60, null);
        await rig.OfferAsync(calls: true);

        await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await rig.VersionCountAsync()).Should().Be(2);
        (await rig.InstalledVersionAsync()).Should().Be("2.0.0");
    }

    private sealed class Rig : IDisposable
    {
        private readonly ReeveDbContext db;
        private readonly ReeveDbContext storageDb;
        private readonly Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider provider;
        private readonly Reeve.Domain.Entities.BlueprintCacheEntry entry;
        private readonly Guid calleeId;
        private Guid workflowId;

        private Rig(
            ReeveDbContext db, ReeveDbContext storageDb, Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider provider,
            Reeve.Domain.Entities.BlueprintCacheEntry entry, BlueprintRepositoryService service, Guid calleeId)
        {
            this.db = db;
            this.storageDb = storageDb;
            this.provider = provider;
            this.entry = entry;
            this.calleeId = calleeId;
            Service = service;
        }

        public BlueprintRepositoryService Service { get; }

        public Guid InstallationId { get; private set; }

        public static async Task<Rig> InstallAsync(string name, bool calls)
        {
            var db = await TestDbContextFactory.CreateAsync($"{name}-{Guid.NewGuid():N}");
            var storageDb = Updates.OpenSecondContext(db);
            var provider = Updates.BuildProvider(storageDb);
            var repo = await Updates.SeedRepositoryAsync(db);
            var callee = Guid.NewGuid();
            var entry = await Updates.SeedCacheEntryAsync(db, provider, repo.Id, "caller-bp", "1.0.0", Content("1.0.0", calls));
            var blocks = ScriptPluginBlockFactory.RegistryWith(new MathBlockFactory(), new SubWorkflowBlockFactory());
            var rig = new Rig(db, storageDb, provider, entry, Updates.BuildService(db, provider, blocks: blocks), callee);
            await db.SeedWorkflowAsync(SeededWorkflow.New(
                callee, "Callee", null, SeededWorkflow.WellFormed(SeededWorkflow.StartOnly), null, null, true, Owner,
                new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)));

            var installed = await rig.Service.InstallBlueprintAsync(
                Owner, Guid.Empty, repo.Id, "caller-bp",
                new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["target"] = callee.ToString() }, NewName: null, FolderId: null),
                approveScripts: false);
            rig.workflowId = installed.WorkflowId;
            rig.InstallationId = await db.BlueprintInstallations.AsNoTracking()
                .Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).SingleAsync();
            return rig;
        }

        public Task SetCalleePolicyAsync(int? timeout, string? retry) => db.WorkflowStore().Workflows
            .Where(w => w.Id == calleeId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(w => w.ExecutionTimeoutSeconds, timeout)
                .SetProperty(w => w.RetryPolicyJson, retry));

        public Task OfferAsync(bool calls) =>
            Updates.UpdateCacheEntryAsync(db, provider, entry, "2.0.0", Content("2.0.0", calls));

        public async Task<int> VersionCountAsync()
        {
            db.ClearBoth();
            return await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId);
        }

        public async Task<string> InstalledVersionAsync()
        {
            db.ClearBoth();
            return await db.BlueprintInstallations.AsNoTracking().Where(i => i.Id == InstallationId).Select(i => i.InstalledVersion).SingleAsync();
        }

        public void Dispose()
        {
            storageDb.Dispose();
            db.Dispose();
        }

        private static string Content(string version, bool calls)
        {
            var node = calls
                ? new { id = "step", blockTypeId = "SubWorkflow", position = new { x = 0, y = 0 }, configuration = (object)new { WorkflowId = "{{input.target}}" } }
                : new { id = "step", blockTypeId = "Math", position = new { x = 0, y = 0 }, configuration = (object)new { Operation = "Add", A = 1, B = 2 } };
            var definition = JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "start", blockTypeId = "WorkflowInput", position = new { x = -100, y = 0 }, configuration = new { } },
                    node,
                    new { id = "note", blockTypeId = "Math", position = new { x = 100, y = 0 }, configuration = new { Operation = "Add", A = 1, B = version[0] - '0' } },
                },
                edges = new[]
                {
                    new { id = "e_start", sourceNodeId = "start", targetNodeId = "step" },
                    new { id = "e_note", sourceNodeId = "step", targetNodeId = "note" },
                },
            });
            return JsonSerializer.Serialize(new
            {
                schemaVersion = "1",
                exportedAtUtc = "2026-05-01T00:00:00+00:00",
                name = $"Caller Blueprint {version}",
                description = (string?)null,
                definitionJson = SeededWorkflow.WellFormed(definition),
                inputParametersJson = (string?)null,
                outputParametersJson = (string?)null,
                inputs = new[] { new { name = "target", label = "Target", required = true, selector = new { type = "device" } } },
            });
        }
    }
}
