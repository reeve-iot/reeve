using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Updates = Reeve.Infrastructure.IntegrationTests.Blueprints.BlueprintRepositoryServiceUpdateRepairTests;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRerenderSecretsTests
{
    private const string Kept = "enc:kept-by-the-workflow";
    private const string Bound = "ref:vault:app/key#value";
    private const string Dropped = "ref:vault:app/old#value";

    private static Guid Owner => Updates.OwnerUserId;

    [Fact]
    public async Task A_rerender_that_brings_a_new_reference_without_secrets_bind_is_refused_and_changes_nothing()
    {
        using var rig = await Rig.InstallAsync(nameof(A_rerender_that_brings_a_new_reference_without_secrets_bind_is_refused_and_changes_nothing), mayBind: false);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Bound));

        var act = async () => await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await act.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be("secret-refused");
        (await rig.VersionCountAsync()).Should().Be(1);
        (await rig.InstalledVersionAsync()).Should().Be("1.0.0");
        (await rig.CurrentHeaderAsync()).Should().BeNull();
        rig.Audited().Should().NotContain(a => a.StartsWith("secrets.", StringComparison.Ordinal) || a == "blueprint.installation.updated");
    }

    [Fact]
    public async Task A_rerender_that_binds_a_reference_and_does_not_compile_audits_nothing_and_changes_nothing()
    {
        using var rig = await Rig.InstallAsync(
            nameof(A_rerender_that_binds_a_reference_and_does_not_compile_audits_nothing_and_changes_nothing), mayBind: true, compilerLacksHttp: true);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Bound));

        var act = async () => await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        await act.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        (await rig.VersionCountAsync()).Should().Be(1);
        (await rig.InstalledVersionAsync()).Should().Be("1.0.0");
        rig.Audited().Should().NotContain(a => a.StartsWith("secrets.", StringComparison.Ordinal) || a == "blueprint.installation.updated");
    }

    [Fact]
    public async Task A_rerender_that_keeps_the_stored_protected_entry_passes_without_secrets_bind_and_audits_no_binding()
    {
        using var rig = await Rig.InstallAsync(nameof(A_rerender_that_keeps_the_stored_protected_entry_passes_without_secrets_bind_and_audits_no_binding), mayBind: false);
        await rig.StoreHeaderAsync(Kept);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Kept));

        await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await rig.VersionCountAsync()).Should().Be(2);
        (await rig.CurrentHeaderAsync()).Should().Be(Kept);
        rig.Audited().Should().NotContain(a => a.StartsWith("secrets.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rerender_that_binds_a_reference_audits_the_binding_after_it_committed()
    {
        using var rig = await Rig.InstallAsync(nameof(A_rerender_that_binds_a_reference_audits_the_binding_after_it_committed), mayBind: true);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Bound));

        await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await rig.CurrentHeaderAsync()).Should().Be(Bound);
        rig.SecretRows().Should().Equal(("secrets.bind", Owner, rig.WorkflowId, Bound));
    }

    [Fact]
    public async Task A_rerender_that_drops_a_stored_reference_audits_the_unbinding()
    {
        using var rig = await Rig.InstallAsync(nameof(A_rerender_that_drops_a_stored_reference_audits_the_unbinding), mayBind: true);
        await rig.StoreHeaderAsync(Dropped);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: null));

        await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        (await rig.CurrentHeaderAsync()).Should().BeNull();
        rig.SecretRows().Should().Equal(("secrets.unbind", Owner, rig.WorkflowId, Dropped));
    }

    [Fact]
    public async Task A_repair_that_binds_a_reference_audits_it_and_one_that_is_refused_stores_nothing()
    {
        using var allowed = await Rig.InstallAsync(nameof(A_repair_that_binds_a_reference_audits_it_and_one_that_is_refused_stores_nothing) + "A", mayBind: true);
        await allowed.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Bound));
        await allowed.Service.RepairInstallationAsync(Owner, Guid.Empty, allowed.InstallationId, new RepairInstallationRequest(new Dictionary<string, object?>()));
        allowed.SecretRows().Should().Equal(("secrets.bind", Owner, allowed.WorkflowId, Bound));

        using var refused = await Rig.InstallAsync(nameof(A_repair_that_binds_a_reference_audits_it_and_one_that_is_refused_stores_nothing) + "B", mayBind: false);
        await refused.OfferAsync(Content("2.0.0", "http://two.invalid/", header: Bound));
        var act = async () => await refused.Service.RepairInstallationAsync(Owner, Guid.Empty, refused.InstallationId, new RepairInstallationRequest(new Dictionary<string, object?>()));

        await act.Should().ThrowAsync<WorkflowSaveRefusedException>();
        (await refused.VersionCountAsync()).Should().Be(1);
        refused.Audited().Should().NotContain(a => a.StartsWith("secrets.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_template_header_that_a_name_rule_catches_is_stored_protected_and_never_in_clear()
    {
        using var rig = await Rig.InstallAsync(nameof(A_template_header_that_a_name_rule_catches_is_stored_protected_and_never_in_clear), mayBind: false);
        await rig.OfferAsync(Content("2.0.0", "http://two.invalid/", header: "Bearer template-token"));

        await rig.Service.UpdateInstallationAsync(Owner, Guid.Empty, rig.InstallationId);

        var stored = await rig.CurrentHeaderAsync();
        stored.Should().StartWith("enc:").And.NotContain("template-token");
    }

    private static string Content(string version, string url, string? header)
    {
        var configuration = new Dictionary<string, object> { ["Url"] = url, ["Method"] = "GET", ["ThrowOnFailure"] = true };
        if (header is not null)
            configuration["Headers"] = new Dictionary<string, string> { ["Authorization"] = header };
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = -100, y = 0 }, configuration = new { } },
                new { id = "http1", blockTypeId = "HttpRequest", position = new { x = 0, y = 0 }, configuration },
            },
            edges = new[] { new { id = "e_start", sourceNodeId = "start", targetNodeId = "http1" } },
        });
        return JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = $"Secret Blueprint {version}",
            description = (string?)null,
            definitionJson = SeededWorkflow.WellFormed(definition),
            inputParametersJson = (string?)null,
            outputParametersJson = (string?)null,
            inputs = Array.Empty<object>(),
        });
    }

    private sealed class TestCodec(bool mayBind) : IWorkflowSecretCodec
    {
        public WorkflowSecretForm Classify(string value) =>
            value.StartsWith("enc:", StringComparison.Ordinal) ? WorkflowSecretForm.Protected
            : value.StartsWith("ref:", StringComparison.Ordinal) ? WorkflowSecretForm.Reference
            : WorkflowSecretForm.Plain;

        public ValueTask<string> ProtectAsync(WorkflowSecretSite site, string plaintext, CancellationToken cancellationToken) =>
            ValueTask.FromResult("enc:" + site.WorkflowId.ToString("N") + ":" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext)));

        public ValueTask AdmitReferencesAsync(
            WorkflowSecretSave save, IReadOnlyList<string> bound, IReadOnlyList<string> unbound, CancellationToken cancellationToken) =>
            mayBind || bound.Count + unbound.Count == 0
                ? ValueTask.CompletedTask
                : throw new WorkflowSecretRefusedException("Binding or dropping a secret reference needs the secrets.bind permission.");

        public ValueTask<string> RevealAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class Rig : IDisposable
    {
        private readonly ReeveDbContext db;
        private readonly ReeveDbContext storageDb;
        private readonly Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider provider;
        private readonly Reeve.Domain.Entities.BlueprintCacheEntry entry;
        private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();

        private Rig(
            ReeveDbContext db, ReeveDbContext storageDb, Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider provider,
            Reeve.Domain.Entities.BlueprintCacheEntry entry, BlueprintRepositoryService service, IAuditWriter audit, Guid workflowId, Guid installationId)
        {
            this.db = db;
            this.storageDb = storageDb;
            this.provider = provider;
            this.entry = entry;
            Service = service;
            this.audit = audit;
            WorkflowId = workflowId;
            InstallationId = installationId;
        }

        public BlueprintRepositoryService Service { get; }

        public Guid WorkflowId { get; }

        public Guid InstallationId { get; }

        public static async Task<Rig> InstallAsync(string name, bool mayBind, bool compilerLacksHttp = false)
        {
            var db = await TestDbContextFactory.CreateAsync(name);
            var storageDb = Updates.OpenSecondContext(db);
            var provider = Updates.BuildProvider(storageDb);
            var repo = await Updates.SeedRepositoryAsync(db);
            var entry = await Updates.SeedCacheEntryAsync(db, provider, repo.Id, "secret-bp", "1.0.0", Content("1.0.0", "http://one.invalid/", header: null));
            var audit = Substitute.For<IAuditWriter>();
            var blocks = new WorkflowBlockRegistry(
                [new MathBlockFactory(), new CSharpScriptBlockFactory(), new SsrfGuardedHttpRequestBlockFactory()], [], true);
            var compilerBlocks = compilerLacksHttp ? new WorkflowBlockRegistry([new MathBlockFactory(), new CSharpScriptBlockFactory()], [], true) : null;
            var service = Updates.BuildService(db, provider, audit, blocks: blocks, codec: new TestCodec(mayBind), compilerBlocks: compilerBlocks);

            var installed = await service.InstallBlueprintAsync(
                Owner, Guid.Empty, repo.Id, "secret-bp",
                new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?>(), NewName: null, FolderId: null),
                approveScripts: false);
            var installationId = await db.BlueprintInstallations.AsNoTracking()
                .Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).SingleAsync();
            audit.ClearReceivedCalls();
            return new Rig(db, storageDb, provider, entry, service, audit, installed.WorkflowId, installationId);
        }

        public Task OfferAsync(string content) => Updates.UpdateCacheEntryAsync(db, provider, entry, "2.0.0", content);

        public async Task<int> VersionCountAsync()
        {
            db.ClearBoth();
            return await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == WorkflowId);
        }

        public async Task<string> InstalledVersionAsync()
        {
            db.ClearBoth();
            return await db.BlueprintInstallations.AsNoTracking().Where(i => i.Id == InstallationId).Select(i => i.InstalledVersion).SingleAsync();
        }

        public async Task<string?> CurrentHeaderAsync()
        {
            db.ClearBoth();
            var json = await db.WorkflowStore().Workflows.AsNoTracking().Where(w => w.Id == WorkflowId)
                .Select(w => w.CurrentVersion!.DefinitionJson).SingleAsync();
            return (string?)HttpNode(JsonNode.Parse(json)!)["configuration"]?["Headers"]?["Authorization"];
        }

        public async Task StoreHeaderAsync(string stored)
        {
            db.ClearBoth();
            var version = await db.WorkflowStore().WorkflowVersions.AsNoTracking().Where(v => v.WorkflowId == WorkflowId)
                .OrderByDescending(v => v.VersionNumber).FirstAsync();
            var definition = JsonNode.Parse(version.DefinitionJson)!;
            HttpNode(definition)["configuration"]!["Headers"] = new JsonObject { ["Authorization"] = stored };
            var text = definition.ToJsonString();
            await db.WorkflowStore().WorkflowVersions.Where(v => v.Id == version.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.DefinitionJson, text));
            db.ClearBoth();
        }

        public List<string> Audited() =>
            [.. audit.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
                .Select(c => ((AuditEntry)c.GetArguments()[0]!).Action)];

        public List<(string Action, Guid Actor, Guid Workflow, string Reference)> SecretRows() =>
            [.. audit.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
                .Select(c => (AuditEntry)c.GetArguments()[0]!)
                .Where(e => e.Action.StartsWith("secrets.", StringComparison.Ordinal))
                .Select(e => (e.Action, e.ActorUserId!.Value, e.EntityId!.Value,
                    JsonSerializer.SerializeToElement(e.Metadata).GetProperty("reference").GetString()!))];

        public void Dispose()
        {
            storageDb.Dispose();
            db.Dispose();
        }

        private static JsonNode HttpNode(JsonNode definition) =>
            definition["nodes"]!.AsArray().OfType<JsonObject>().Single(n => (string?)n["id"] == "http1");
    }
}
