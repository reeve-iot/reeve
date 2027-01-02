using System.Security.Cryptography;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRepositoryServiceUpdateRepairTests
{
    internal static readonly Guid OwnerUserId = Guid.NewGuid();

    [Fact]
    public async Task Update_applies_rerendered_definition()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_applies_rerendered_definition));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);

        var repo = await SeedRepositoryAsync(db);

        var v1Content = BlueprintContentWithThreshold("v1-node", "1.0.0");
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "threshold-bp", "1.0.0", v1Content);

        var service = BuildService(db, provider);

        var installResp = await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "threshold-bp",
            new InstallBlueprintWithInputsRequest(
                "1.0.0",
                new Dictionary<string, object?> { ["threshold"] = 10L },
                NewName: null,
                FolderId: null),
            approveScripts: false);

        var workflowId = installResp.WorkflowId;

        db.ClearBoth();
        var installedVersion = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();
        installedVersion.Should().Contain("v1-node", "install must render definition body A");

        var v2Content = BlueprintContentWithThreshold("v2-node", "2.0.0");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", v2Content);

        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.WorkflowId == workflowId)
            .Select(i => i.Id)
            .FirstAsync();

        var result = await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        result.RequiresNewBindings.Should().BeFalse("the input schema is unchanged between v1 and v2");

        db.ClearBoth();
        var currentDefinition = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();

        currentDefinition.Should().Contain("v2-node",
            "update must persist the re-rendered definition (a new WorkflowVersion) — the bound " +
            "CurrentVersion.DefinitionJson must reflect the v2 body, not stay stale at v1");
        currentDefinition.Should().NotContain("v1-node",
            "the stale v1 definition must be replaced by the re-rendered v2 definition");
        currentDefinition.Should().Contain("10",
            "the retained threshold binding (10) must remain substituted in the re-rendered definition");
    }

    [Fact]
    public async Task A_catalogue_update_to_a_new_version_records_that_version_in_the_install_history()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_catalogue_update_to_a_new_version_records_that_version_in_the_install_history));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "history-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var service = BuildService(db, provider);
        await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "history-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false);
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repo.Id, "history-bp", "1.0.0", new DateTimeOffset(2026, 4, 30, 0, 0, 0, TimeSpan.Zero), OwnerUserId));
        await db.SaveChangesAsync();
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.RepositoryId == repo.Id).Select(i => i.Id).FirstAsync();

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        db.ClearBoth();
        var versions = await db.BlueprintInstalls.AsNoTracking()
            .Where(i => i.RepositoryId == repo.Id && !i.IsDeleted)
            .OrderBy(i => i.InstalledAtUtc).Select(i => i.Version).ToListAsync();
        versions.Should().Equal("1.0.0", "2.0.0");
        var recorded = await db.BlueprintInstalls.AsNoTracking().FirstAsync(i => i.RepositoryId == repo.Id && i.Version == "2.0.0");
        (await provider.ForCore("blueprint-marketplace").ExistsAsync(recorded.ObjectStorageKey, CancellationToken.None))
            .Should().BeTrue("a rollback to the recorded version reads its content snapshot and bindings");
        var installed = (await MarketplaceOver(db, provider).GetInstalledBlueprintsAsync(OwnerUserId))
            .Should().ContainSingle(i => i.BlueprintSlug == "history-bp").Subject;
        installed.InstalledVersion.Should().Be("2.0.0");
        installed.PriorVersionCount.Should().Be(1);
    }

    [Fact]
    public async Task A_repair_to_a_new_catalogue_version_records_that_version_in_the_install_history()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_repair_to_a_new_catalogue_version_records_that_version_in_the_install_history));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "repair-version-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var service = BuildService(db, provider);
        await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "repair-version-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false);
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repo.Id, "repair-version-bp", "1.0.0", new DateTimeOffset(2026, 4, 30, 0, 0, 0, TimeSpan.Zero), OwnerUserId));
        await db.SaveChangesAsync();
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.RepositoryId == repo.Id).Select(i => i.Id).FirstAsync();

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        db.ClearBoth();
        var recorded = await db.BlueprintInstalls.AsNoTracking()
            .SingleAsync(i => i.RepositoryId == repo.Id && i.Version == "2.0.0");
        (await provider.ForCore("blueprint-marketplace").ExistsAsync(recorded.ObjectStorageKey, CancellationToken.None))
            .Should().BeTrue("a rollback to the recorded version reads its content snapshot and bindings");
        var installed = (await MarketplaceOver(db, provider).GetInstalledBlueprintsAsync(OwnerUserId))
            .Should().ContainSingle(i => i.BlueprintSlug == "repair-version-bp").Subject;
        installed.InstalledVersion.Should().Be("2.0.0");
        installed.PriorVersionCount.Should().Be(1);
    }

    private static BlueprintMarketplaceService MarketplaceOver(ReeveDbContext db, IObjectStorageProvider provider) => new(
        db, null!, Substitute.For<IAuditWriter>(), new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero)),
        Options.Create(new BlueprintMarketplaceOptions()), provider, new IndexesConfigFromRows(db));

    [Fact]
    public async Task A_repair_that_keeps_the_catalogue_version_adds_no_install_history_row()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_repair_that_keeps_the_catalogue_version_adds_no_install_history_row));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        await SeedCacheEntryAsync(db, provider, repo.Id, "repair-history-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var service = BuildService(db, provider);
        await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "repair-history-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false);
        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.RepositoryId == repo.Id).Select(i => i.Id).FirstAsync();

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        db.ClearBoth();
        (await db.BlueprintInstalls.AsNoTracking().CountAsync(i => i.RepositoryId == repo.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Install_and_an_update_that_drops_a_stored_binding_are_audited_with_their_versions_and_the_dropped_input()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Install_and_an_update_that_drops_a_stored_binding_are_audited_with_their_versions_and_the_dropped_input));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "audit-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var service = BuildService(db, provider, audit);
        AuditEntry Audited(string action) => audit.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<AuditEntry>()
            .Should().ContainSingle(a => a.Action == action).Subject;

        await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "audit-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false);
        var installation = await db.BlueprintInstallations.SingleAsync(i => i.RepositoryId == repo.Id);
        installation.UpdateBindings("""{"threshold":10,"retired":"kept from an older version"}""", installation.SourceVersion);
        await db.SaveChangesAsync();
        db.ClearBoth();
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installation.Id);

        var installed = Audited("blueprint.installation.created");
        installed.ActorUserId.Should().Be(OwnerUserId);
        installed.EntityType.Should().Be("BlueprintInstallation");
        installed.EntityId.Should().Be(installation.Id);
        JsonSerializer.Serialize(installed.Metadata).Should().Be(
            $$"""{"blueprintId":"audit-bp","repoId":"{{repo.Id}}","version":"1.0.0"}""");
        var updated = Audited("blueprint.installation.updated");
        updated.EntityType.Should().Be("BlueprintInstallation");
        updated.EntityId.Should().Be(installation.Id);
        JsonSerializer.Serialize(updated.Metadata).Should().Be(
            """{"BlueprintId":"audit-bp","version":"2.0.0","droppedInputs":["retired"]}""");
        db.ClearBoth();
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installation.Id)).InputBindingsJson
            .Should().NotContain("retired");
    }

    [Fact]
    public async Task An_install_into_a_folder_keeps_the_workflow_there_through_an_update()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_install_into_a_folder_keeps_the_workflow_there_through_an_update));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "folder-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var folder = new AutomationFolder(Guid.NewGuid(), "Installs", null, null, OwnerUserId, DateTimeOffset.UtcNow);
        db.AutomationFolders.Add(folder);
        await db.SaveChangesAsync();
        db.ClearBoth();
        var service = BuildService(db, provider);

        var installed = await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "folder-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: folder.Id),
            approveScripts: false);

        (await FolderOfAsync(db, installed.WorkflowId)).Should().Be(folder.Id.ToString("D"));

        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        var installationId = await db.BlueprintInstallations.AsNoTracking().Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).FirstAsync();
        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await FolderOfAsync(db, installed.WorkflowId)).Should().Be(folder.Id.ToString("D"), "an update re-renders the definition and moves nothing");
    }

    [Fact]
    public async Task An_install_into_a_folder_the_caller_does_not_own_is_refused_and_stores_nothing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_install_into_a_folder_the_caller_does_not_own_is_refused_and_stores_nothing));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var repo = await SeedRepositoryAsync(db);
        await SeedCacheEntryAsync(db, provider, repo.Id, "refused-bp", "1.0.0", BlueprintContentWithThreshold("v1-node", "1.0.0"));
        var other = Guid.NewGuid();
        await db.SeedUserAsync(other);
        var theirs = new AutomationFolder(Guid.NewGuid(), "Theirs", null, null, other, DateTimeOffset.UtcNow);
        db.AutomationFolders.Add(theirs);
        await db.SaveChangesAsync();
        db.ClearBoth();
        var service = BuildService(db, provider);

        var install = () => service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "refused-bp",
            new InstallBlueprintWithInputsRequest("1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: theirs.Id),
            approveScripts: false);

        (await install.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be(WorkflowFolderRefusalCodes.FolderNotFound);
        db.ClearBoth();
        (await db.WorkflowStore().Workflows.AsNoTracking().CountAsync()).Should().Be(0);
        (await db.BlueprintInstallations.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private static async Task<string?> FolderOfAsync(ReeveDbContext db, Guid workflowId)
    {
        db.ClearBoth();
        var metadata = await db.WorkflowStore().Workflows.AsNoTracking().Where(w => w.Id == workflowId).Select(w => w.HostMetadata).SingleAsync();
        return metadata?.GetValueOrDefault("folderId");
    }

    [Fact]
    public async Task Repair_persists_new_binding_in_definition()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_persists_new_binding_in_definition));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);

        var repo = await SeedRepositoryAsync(db);

        var content = BlueprintContentWithThreshold("repair-node", "1.0.0");
        await SeedCacheEntryAsync(db, provider, repo.Id, "repair-bp", "1.0.0", content);

        var service = BuildService(db, provider);

        var installResp = await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "repair-bp",
            new InstallBlueprintWithInputsRequest(
                "1.0.0",
                new Dictionary<string, object?> { ["threshold"] = 10L },
                NewName: null,
                FolderId: null),
            approveScripts: false);

        var workflowId = installResp.WorkflowId;

        db.ClearBoth();
        var installedDefinition = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();
        installedDefinition.Should().Contain("10", "install must substitute threshold = 10");

        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.WorkflowId == workflowId)
            .Select(i => i.Id)
            .FirstAsync();

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        db.ClearBoth();
        var repairedDefinition = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();

        repairedDefinition.Should().Contain("99",
            "repair must persist the re-rendered definition with the NEW binding (99) into " +
            "CurrentVersion.DefinitionJson");
        ThresholdOf(repairedDefinition).Should().Be(99,
            "the stale binding (10) must be replaced by the repaired binding (99) in the rendered definition");
    }

    [Fact]
    public async Task Repair_throws_and_does_not_mark_active_when_content_undeserializable()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Repair_throws_and_does_not_mark_active_when_content_undeserializable));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);

        var repo = await SeedRepositoryAsync(db);

        var content = BlueprintContentWithThreshold("tamper-node", "1.0.0");
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "tamper-bp", "1.0.0", content);

        var service = BuildService(db, provider);

        var installResp = await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "tamper-bp",
            new InstallBlueprintWithInputsRequest(
                "1.0.0",
                new Dictionary<string, object?> { ["threshold"] = 10L },
                NewName: null,
                FolderId: null),
            approveScripts: false);

        var workflowId = installResp.WorkflowId;

        db.ClearBoth();
        var installedDefinition = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();
        installedDefinition.Should().Contain("tamper-node", "install must render the valid v1 body");
        installedDefinition.Should().Contain("10", "install must substitute threshold = 10");

        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.WorkflowId == workflowId)
            .Select(i => i.Id)
            .FirstAsync();

        var store = provider.ForCore("blueprint-cache");
        await store.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes("this is not valid blueprint json"),
            options: null, CancellationToken.None);

        var act = async () => await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        await act.Should().ThrowAsync<BlueprintTamperedOrUnavailableException>(
            "a repair that cannot re-render the definition (undeserializable content) must FAIL exactly " +
            "as UpdateInstallationAsync does — it must not report success on a stale definition");

        db.ClearBoth();
        var installationAfter = await db.BlueprintInstallations.AsNoTracking()
            .FirstAsync(i => i.Id == installationId);
        installationAfter.InputBindingsJson.Should().NotContain("99",
            "the repair must roll back — the new binding (99) must NOT be persisted when the re-render fails");

        var definitionAfter = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId)
            .Select(w => w.CurrentVersion!.DefinitionJson)
            .FirstAsync();
        definitionAfter.Should().Contain("tamper-node",
            "the failed repair must leave the original rendered definition intact (no stale-success swap)");
        definitionAfter.Should().Contain("10",
            "the original threshold (10) must remain — the failed repair must not partially apply 99");
        definitionAfter.Should().NotContain("99",
            "the un-rendered new binding (99) must never reach the executed definition on a failed repair");
    }

    [Fact]
    public async Task Update_whose_rendering_does_not_compile_is_refused_and_rolled_back()
    {
        var dbName = nameof(Update_whose_rendering_does_not_compile_is_refused_and_rolled_back);
        using var db = await TestDbContextFactory.CreateAsync(dbName);
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "refused-bp");
        var revisionBefore = await RevisionAsync(db, workflowId);

        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", compiles: false));

        var act = async () => await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await act.Should().ThrowAsync<WorkflowDoesNotCompileException>())
            .Which.Diagnostics.Should().Contain(d => d.RuleId == CompilationRules.RequiredInputUnfed);

        db.ClearBoth();
        var workflow = await db.WorkflowStore().Workflows.AsNoTracking()
            .Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflowId);
        workflow.CurrentVersion!.DefinitionJson.Should().Contain("v1-node", "the refused rendering never becomes current");
        workflow.Revision.Should().Be(revisionBefore, "the bump is rolled back with the rest of the re-render");
        (await db.WorkflowStore().WorkflowVersions.CountAsync(v => v.WorkflowId == workflowId)).Should().Be(1);
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .SourceVersion.Should().Be("1.0.0", "the installation is not moved to a version it could not render");
    }

    [Fact]
    public async Task Update_moves_the_revision_before_any_other_write_of_its_transaction()
    {
        var dbName = nameof(Update_moves_the_revision_before_any_other_write_of_its_transaction);
        using var db = await TestDbContextFactory.CreateAsync(dbName);
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "bump-bp");
        var revisionBefore = await RevisionAsync(db, workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        var connectionString = db.Database.GetConnectionString()!;

        IReadOnlyList<string> written;
        var update = Task.CompletedTask;
        try
        {
            await using (var holder = await HoldWorkflowRowAsync(connectionString, workflowId))
            {
                update = Task.Run(() => service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId));
                var waiters = await LockWaitersAsync(connectionString, 1, update);
                written = await RelationsWrittenByAsync(connectionString, waiters[0]);
            }

            await update;
        }
        finally
        {
            await SettleAsync(update);
        }

        written.Should().Equal(["workflows"],
            "the revision bump is the re-render's first write: nothing else is written before it takes the row");
        db.ClearBoth();
        (await RevisionAsync(db, workflowId)).Should().Be(revisionBefore + 1);
    }

    [Fact]
    public async Task Two_replicas_repairing_one_installation_at_once_both_commit_one_after_the_other()
    {
        var dbName = nameof(Two_replicas_repairing_one_installation_at_once_both_commit_one_after_the_other);
        using var db = await TestDbContextFactory.CreateAsync(dbName);
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, _, workflowId, installationId) = await InstallAsync(db, provider, "race-bp");
        var revisionBefore = await RevisionAsync(db, workflowId);
        var connectionString = db.Database.GetConnectionString()!;

        await using var replicaA = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        await using var replicaB = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        using var storageA = OpenSecondContext(replicaA);
        using var storageB = OpenSecondContext(replicaB);
        var serviceA = BuildService(replicaA, BuildProvider(storageA));
        var serviceB = BuildService(replicaB, BuildProvider(storageB));

        var repairs = Task.CompletedTask;
        try
        {
            await using (var holder = await HoldWorkflowRowAsync(connectionString, workflowId))
            {
                var a = Task.Run(() => serviceA.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
                    new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 20L })));
                var b = Task.Run(() => serviceB.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
                    new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 30L })));
                repairs = Task.WhenAll(a, b);
                await LockWaitersAsync(connectionString, 2, repairs);
            }

            await repairs;
        }
        finally
        {
            await SettleAsync(repairs);
        }

        db.ClearBoth();
        var versions = await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .Where(v => v.WorkflowId == workflowId).OrderBy(v => v.VersionNumber).ToListAsync();
        versions.Select(v => v.VersionNumber).Should().Equal([1, 2, 3], "neither re-render overwrote the other's version");
        var workflow = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == workflowId);
        workflow.CurrentVersionId.Should().Be(versions[2].Id, "the re-render that committed last is current");
        workflow.Revision.Should().Be(revisionBefore + 2);

        var bindings = (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .InputBindingsJson;
        var last = JsonElement.Parse(bindings).GetProperty("threshold").GetInt32();
        last.Should().BeOneOf(20, 30);
        ThresholdOf(versions[2].DefinitionJson).Should().Be(last,
            "the installation and the current version are the same re-render's");
        ThresholdOf(versions[1].DefinitionJson).Should().Be(last == 30 ? 20 : 30);
    }

    [Fact]
    public async Task Repair_records_the_version_it_rendered_and_no_update_is_offered_afterwards()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Repair_records_the_version_it_rendered_and_no_update_is_offered_afterwards));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) = await InstallAsync(db, provider, "repair-version-bp");
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var service = BuildService(db, provider, audit);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        (await service.CheckForUpdatesAsync(OwnerUserId)).Should().ContainSingle(u => u.WorkflowId == workflowId);

        var repaired = await service.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        db.ClearBoth();
        var definition = await db.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId).Select(w => w.CurrentVersion!.DefinitionJson).FirstAsync();
        definition.Should().Contain("v2-node", "the repair renders the latest cached content");
        repaired.InstalledVersion.Should().Be("2.0.0", "the installation names the content that now runs");
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .InstalledVersion.Should().Be("2.0.0");
        (await service.CheckForUpdatesAsync(OwnerUserId)).Should().BeEmpty("the repaired installation already runs the latest version");
        var row = audit.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<AuditEntry>()
            .Single(a => a.Action == "blueprint.installation.repaired");
        var meta = JsonSerializer.SerializeToElement(row.Metadata);
        meta.GetProperty("version").GetString().Should().Be("2.0.0");
        meta.GetProperty("previousVersion").GetString().Should().Be("1.0.0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_and_repair_refuse_a_tampered_entry_and_change_nothing(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync($"gate-tampered-{repair}");
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "gate-tampered-bp");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0"), tampered: true);

        var act = () => ReRenderAsync(service, repair, installationId);

        await act.Should().ThrowAsync<BlueprintTamperedOrUnavailableException>();
        await AssertNothingAppliedAsync(db, workflowId, installationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_and_repair_refuse_an_entry_whose_content_is_missing_and_change_nothing(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync($"gate-missing-{repair}");
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "gate-missing-bp");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));
        await provider.ForCore("blueprint-cache").DeleteAsync(entry.ContentKey);

        var act = () => ReRenderAsync(service, repair, installationId);

        await act.Should().ThrowAsync<BlueprintTamperedOrUnavailableException>();
        await AssertNothingAppliedAsync(db, workflowId, installationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_and_repair_refuse_a_new_script_node_without_the_scripting_permission(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync($"gate-script-permission-{repair}");
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "gate-script-permission-bp");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", withScriptNode: true));

        var act = () => ReRenderAsync(service, repair, installationId);

        await act.Should().ThrowAsync<WorkflowScriptingPermissionException>();
        await AssertNothingAppliedAsync(db, workflowId, installationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_and_repair_refuse_a_new_community_script_node_without_approval(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync($"gate-script-approval-{repair}");
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) = await InstallAsync(db, provider, "gate-script-approval-bp");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", withScriptNode: true));
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.WorkflowsScripting]));
        var service = BuildService(db, provider, authorization: authorization);

        var act = () => ReRenderAsync(service, repair, installationId);

        await act.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>();
        await AssertNothingAppliedAsync(db, workflowId, installationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_and_repair_of_a_community_blueprint_with_an_unchanged_script_need_approval_each_time(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync($"gate-approval-each-time-{repair}");
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.WorkflowsScripting]));
        var service = BuildService(db, provider, authorization: authorization);
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, "gate-approval-bp", "1.0.0",
            BlueprintContentWithThreshold("v1-node", "1.0.0", withScriptNode: true));
        var installed = await service.InstallBlueprintAsync(OwnerUserId, Guid.Empty, repo.Id, "gate-approval-bp",
            new InstallBlueprintWithInputsRequest(
                "1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: true);
        db.ClearBoth();
        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).FirstAsync();
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", withScriptNode: true));

        var refused = () => ReRenderAsync(service, repair, installationId);

        await refused.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>();
        await AssertNothingAppliedAsync(db, installed.WorkflowId, installationId);

        await ReRenderAsync(service, repair, installationId, approveScripts: true);

        db.ClearBoth();
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .InstalledVersion.Should().Be("2.0.0");
    }

    [Fact]
    public async Task Repair_leaves_a_workflow_the_user_switched_off_switched_off()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_leaves_a_workflow_the_user_switched_off_switched_off));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "repair-off-bp");
        await SetWorkflowEnabledAsync(db, workflowId, false);

        await ReRenderAsync(service, repair: true, installationId);

        (await WorkflowEnabledAsync(db, workflowId)).Should().BeFalse(
            "only a binding error's disable is undone by a repair");
    }

    [Fact]
    public async Task Repair_drops_the_bindings_of_inputs_the_new_version_removed_and_audits_them()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_drops_the_bindings_of_inputs_the_new_version_removed_and_audits_them));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var (_, _, _, installationId) = await InstallAsync(db, provider, "repair-drop-bp");
        var service = BuildService(db, provider, audit);

        await service.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L, ["retired"] = "x" }));

        db.ClearBoth();
        var stored = (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId)).InputBindingsJson;
        stored.Should().Contain("threshold").And.NotContain("retired");
        var repaired = audit.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<AuditEntry>()
            .Single(a => a.Action == "blueprint.installation.repaired");
        JsonSerializer.Serialize(repaired.Metadata).Should().Contain("retired");
    }

    private static Task ReRenderAsync(
        BlueprintRepositoryService service, bool repair, Guid installationId, bool approveScripts = false) =>
        repair
            ? service.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
                new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }), approveScripts)
            : service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId, approveScripts);

    private static async Task AssertNothingAppliedAsync(ReeveDbContext db, Guid workflowId, Guid installationId)
    {
        db.ClearBoth();
        var definition = await db.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion)
            .Where(w => w.Id == workflowId).Select(w => w.CurrentVersion!.DefinitionJson).FirstAsync();
        definition.Should().Contain("v1-node").And.NotContain("v2-node", "a refused re-render never reaches the workflow");
        var installation = await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        installation.InstalledVersion.Should().Be("1.0.0", "the installation is not moved to content that was refused");
        installation.InputBindingsJson.Should().NotContain("99");
    }

    [Fact]
    public async Task Update_leaves_a_workflow_the_user_switched_off_switched_off()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_leaves_a_workflow_the_user_switched_off_switched_off));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "off-bp");
        await SetWorkflowEnabledAsync(db, workflowId, false);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await WorkflowEnabledAsync(db, workflowId)).Should().BeFalse(
            "an update re-renders the definition; it does not turn on a workflow the user switched off");
    }

    [Fact]
    public async Task Update_re_enables_the_workflow_a_binding_error_disabled()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_re_enables_the_workflow_a_binding_error_disabled));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "broken-bp");
        await SetWorkflowEnabledAsync(db, workflowId, false);
        await MarkBindingErrorAsync(db, installationId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await WorkflowEnabledAsync(db, workflowId)).Should().BeTrue("the update repairs the binding error that switched it off");
    }

    [Fact]
    public async Task Update_scans_the_new_version_in_its_transaction()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_scans_the_new_version_in_its_transaction));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "update-scan-bp", probe);
        probe.Reset(workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        probe.DefinitionWhenScanned.Should().Contain("v2-node", "the scan runs on what the update writes");
        probe.Scanned.Should().Equal(workflowId);
    }

    [Fact]
    public async Task Repair_scans_the_new_version_in_its_transaction()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_scans_the_new_version_in_its_transaction));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "repair-scan-bp", probe);
        probe.Reset(workflowId);

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        ThresholdOf(probe.DefinitionWhenScanned!).Should().Be(99, "the scan runs on what the repair writes");
        probe.Scanned.Should().Equal(workflowId);
    }

    [Fact]
    public async Task Repair_with_identical_rerender_writes_no_version_and_does_not_scan_devices()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Repair_with_identical_rerender_writes_no_version_and_does_not_scan_devices));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "repair-noop-bp", probe);
        var versionCountBefore = await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .CountAsync(v => v.WorkflowId == workflowId);
        probe.Reset(workflowId);

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 10L }));

        var versionCountAfter = await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .CountAsync(v => v.WorkflowId == workflowId);
        versionCountAfter.Should().Be(versionCountBefore, "an identical repair must not create a workflow version");
        probe.Scanned.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_with_identical_rerender_writes_no_version_and_does_not_scan_devices()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_with_identical_rerender_writes_no_version_and_does_not_scan_devices));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "update-noop-bp", probe);
        var versionCountBefore = await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId);
        probe.Reset(workflowId);

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId))
            .Should().Be(versionCountBefore);
        probe.Scanned.Should().BeEmpty();
    }

    [Fact]
    public async Task Repair_with_identical_parameters_writes_no_version()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_with_identical_parameters_writes_no_version));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "repair-params-bp", probe,
            inputParametersJson: "[{\"name\":\"n\",\"type\":\"Int\"}]",
            outputParametersJson: "[{\"name\":\"result\",\"type\":\"Int\"}]");
        var versionCountBefore = await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId);
        probe.Reset(workflowId);

        await service.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 10L }));

        (await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId))
            .Should().Be(versionCountBefore);
        probe.Scanned.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_with_parameters_only_change_writes_version_and_scans()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_with_parameters_only_change_writes_version_and_scans));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, entry, workflowId, _) = await InstallAsync(db, provider, "update-params-bp", probe,
            inputParametersJson: "[{\"name\":\"n\",\"type\":\"Int\"}]");
        probe.Reset(workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v1-node", "2.0.0", inputParametersJson: "[{\"name\":\"n\",\"type\":\"String\"}]"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty,
            await db.BlueprintInstallations.AsNoTracking().Where(i => i.WorkflowId == workflowId).Select(i => i.Id).SingleAsync());

        (await db.WorkflowStore().WorkflowVersions.AsNoTracking().CountAsync(v => v.WorkflowId == workflowId)).Should().Be(2);
        probe.Scanned.Should().Equal(workflowId);
    }

    [Fact]
    public async Task An_update_that_does_not_compile_scans_nothing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_update_that_does_not_compile_scans_nothing));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var probe = new ScanProbe(db);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "refused-scan-bp", probe);
        probe.Reset(workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", compiles: false));

        var act = async () => await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        await act.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        probe.Scanned.Should().BeEmpty();
    }

    private const string RoomInput = "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true}]";

    private const string RoomAndTargetInputs =
        "[{\"name\":\"Room\",\"displayName\":\"Room\",\"type\":\"String\",\"isRequired\":true},"
        + "{\"name\":\"Target\",\"displayName\":\"Target\",\"type\":\"Number\",\"isRequired\":true}]";

    private static async Task<Guid> BindAutomationAsync(ReeveDbContext db, Guid workflowId)
    {
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var automation = new Automation(Guid.NewGuid(), $"Bound-{Guid.NewGuid():N}", null, workflowId,
            "{\"Room\":\"hall\"}", true, false, OwnerUserId, now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "Webhook", "{}", true, now));
        await db.SaveChangesAsync();
        db.ClearBoth();
        return automation.Id;
    }

    private static IObjectStorageProvider WritingSnapshotsBy(IObjectStorageProvider real, Func<Task> write)
    {
        var snapshots = Substitute.For<IObjectStorage>();
        snapshots.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => write());
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>())
            .Returns(call => call.Arg<string>() == "blueprint-marketplace" ? snapshots : real.ForCore(call.Arg<string>()));
        return provider;
    }

    [Fact]
    public async Task An_update_that_changes_the_inputs_holds_the_bound_automation_in_the_commit_that_applies_it()
    {
        var dbName = nameof(An_update_that_changes_the_inputs_holds_the_bound_automation_in_the_commit_that_applies_it);
        using var db = await TestDbContextFactory.CreateAsync(dbName);
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) = await InstallAsync(db, provider, "inputs-bp", inputParametersJson: RoomInput);
        var automationId = await BindAutomationAsync(db, workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", inputParametersJson: RoomAndTargetInputs));
        var commits = new WorkflowPublishSettlementTests.CommitCounter();
        await using var updateDb = ModelFindingSaveScanTests.GatedContext(dbName, commits);
        var events = new RecordedEvents();

        await BuildService(updateDb, provider, events: events)
            .UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        commits.Count.Should().Be(1);
        events.Of<AutomationHoldsChanged>().Should().ContainSingle().Which.AutomationIds.Should().Equal(automationId);
        (await db.AutomationHolds.AsNoTracking().Where(hold => hold.AutomationId == automationId)
            .Select(hold => hold.Reason).ToListAsync()).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
    }

    private static Func<Task> Publishing(ReeveDbContext db, Guid workflowId, Func<WorkflowVersion, (string Definition, string? Inputs)> change) =>
        async () =>
        {
            await using var other = OpenSecondContext(db);
            var current = await other.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion)
                .SingleAsync(w => w.Id == workflowId);
            var (definition, inputs) = change(current.CurrentVersion!);
            var clock = new TestClock(new DateTimeOffset(2026, 5, 3, 0, 0, 0, TimeSpan.Zero));
            await BuildWorkflowService(other, clock, ScriptPluginBlockFactory.RegistryWith(new MathBlockFactory()))
                .UpdateWorkflowAsync(OwnerUserId, workflowId,
                    new UpdateWorkflowRequest(current.Name, null, definition, inputs, null, AutoPublish: true));
        };

    [Fact]
    public async Task An_update_with_nothing_compiled_is_refused_when_the_workflow_was_published_meanwhile()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(An_update_with_nothing_compiled_is_refused_when_the_workflow_was_published_meanwhile));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) = await InstallAsync(db, provider, "raced-bp");
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v1-node", "2.0.0"));
        var raced = WritingSnapshotsBy(provider, Publishing(db, workflowId,
            current => (current.DefinitionJson.Replace("v1-node", "raced-node"), null)));

        var update = () => BuildService(db, raced).UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        await update.Should().ThrowAsync<DuplicateResourceException>();
        db.ClearBoth();
        var workflow = await db.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion)
            .SingleAsync(w => w.Id == workflowId);
        workflow.CurrentVersion!.DefinitionJson.Should().Contain("raced-node");
        (await db.WorkflowStore().WorkflowVersions.CountAsync(v => v.WorkflowId == workflowId)).Should().Be(2);
        (await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId))
            .InstalledVersion.Should().Be("1.0.0");
        (await db.BlueprintInstalls.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_update_holds_against_the_inputs_it_replaced_when_the_workflow_was_published_while_it_compiled()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(An_update_holds_against_the_inputs_it_replaced_when_the_workflow_was_published_while_it_compiled));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) =
            await InstallAsync(db, provider, "replaced-bp", inputParametersJson: RoomAndTargetInputs);
        var automationId = await BindAutomationAsync(db, workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", inputParametersJson: RoomAndTargetInputs));
        var raced = WritingSnapshotsBy(provider, Publishing(db, workflowId, current => (current.DefinitionJson, RoomInput)));

        await BuildService(db, raced).UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        db.ClearBoth();
        (await db.AutomationHolds.AsNoTracking().Where(hold => hold.AutomationId == automationId)
            .Select(hold => hold.Reason).ToListAsync()).Should().Equal(AutomationDisabledReasons.WorkflowInputsChanged);
        (await db.WorkflowStore().WorkflowVersions.CountAsync(v => v.WorkflowId == workflowId)).Should().Be(3);
    }

    [Fact]
    public async Task An_update_whose_snapshot_cannot_be_written_changes_nothing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(An_update_whose_snapshot_cannot_be_written_changes_nothing));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (_, entry, workflowId, installationId) = await InstallAsync(db, provider, "unwritten-bp", inputParametersJson: RoomInput);
        var automationId = await BindAutomationAsync(db, workflowId);
        var revisionBefore = await RevisionAsync(db, workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0",
            BlueprintContentWithThreshold("v2-node", "2.0.0", inputParametersJson: RoomAndTargetInputs));
        var failing = WritingSnapshotsBy(provider, () => throw new IOException("The object storage is unreachable."));

        var update = () => BuildService(db, failing).UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        await update.Should().ThrowAsync<IOException>();
        await AssertNothingAppliedAsync(db, workflowId, installationId);
        (await RevisionAsync(db, workflowId)).Should().Be(revisionBefore);
        (await db.BlueprintInstalls.AsNoTracking().CountAsync()).Should().Be(0);
        (await db.AutomationHolds.AsNoTracking().CountAsync(hold => hold.AutomationId == automationId)).Should().Be(0);
    }

    private sealed class ScanProbe(ReeveDbContext db) : IDeviceReferenceSource
    {
        private Guid _workflowId;

        public string ObjectType => "workflow";

        public List<Guid> Scanned { get; } = [];

        public string? DefinitionWhenScanned { get; private set; }

        public void Reset(Guid workflowId)
        {
            _workflowId = workflowId;
            Scanned.Clear();
        }

        public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>([]);

        public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(
            IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
        {
            Scanned.AddRange(objectIds);
            DefinitionWhenScanned = await db.WorkflowStore().Workflows.AsNoTracking()
                .Where(w => w.Id == _workflowId)
                .Select(w => w.CurrentVersion!.DefinitionJson)
                .SingleOrDefaultAsync(cancellationToken);
            return [];
        }
    }

    [Fact]
    public async Task Repair_keeps_off_a_workflow_the_user_switched_off_before_the_binding_error()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Repair_keeps_off_a_workflow_the_user_switched_off_before_the_binding_error));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, _, workflowId, installationId) = await InstallAsync(db, provider, "repair-off-bp");
        await SetWorkflowEnabledAsync(db, workflowId, false);
        await MarkBindingErrorAsync(db, installationId, switchedWorkflowOff: false);

        await service.RepairInstallationAsync(
            OwnerUserId, Guid.Empty, installationId,
            new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 99L }));

        (await WorkflowEnabledAsync(db, workflowId)).Should().BeFalse(
            "the binding error did not switch the workflow off, so the repair does not switch it on");
    }

    [Fact]
    public async Task Update_keeps_off_a_workflow_the_user_switched_off_before_the_binding_error()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Update_keeps_off_a_workflow_the_user_switched_off_before_the_binding_error));
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "update-off-bp");
        await SetWorkflowEnabledAsync(db, workflowId, false);
        await MarkBindingErrorAsync(db, installationId, switchedWorkflowOff: false);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        await service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId);

        (await WorkflowEnabledAsync(db, workflowId)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rerender_over_an_unpublished_draft_is_refused_until_the_caller_confirms_the_discard(bool repair)
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_rerender_over_an_unpublished_draft_is_refused_until_the_caller_confirms_the_discard) + repair);
        using var storageDb = OpenSecondContext(db);
        var provider = BuildProvider(storageDb);
        var (service, entry, workflowId, installationId) = await InstallAsync(db, provider, "draft-bp");
        var draftId = await AddDraftAsync(db, workflowId);
        await UpdateCacheEntryAsync(db, provider, entry, "2.0.0", BlueprintContentWithThreshold("v2-node", "2.0.0"));

        Task Rerender(bool discardDraft) => repair
            ? service.RepairInstallationAsync(OwnerUserId, Guid.Empty, installationId,
                new RepairInstallationRequest(new Dictionary<string, object?> { ["threshold"] = 10L }), discardDraft: discardDraft)
            : service.UpdateInstallationAsync(OwnerUserId, Guid.Empty, installationId, discardDraft: discardDraft);

        await FluentActions.Awaiting(() => Rerender(discardDraft: false))
            .Should().ThrowAsync<BlueprintWorkflowDraftWouldBeDiscardedException>();
        db.ClearBoth();
        var refused = await db.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflowId);
        refused.DraftVersionId.Should().Be(draftId);
        refused.CurrentVersion!.DefinitionJson.Should().Contain("v1-node");

        await Rerender(discardDraft: true);
        db.ClearBoth();
        var confirmed = await db.WorkflowStore().Workflows.AsNoTracking().Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflowId);
        confirmed.DraftVersionId.Should().BeNull();
        confirmed.CurrentVersion!.DefinitionJson.Should().Contain("v2-node");
    }

    private static async Task<Guid> AddDraftAsync(ReeveDbContext db, Guid workflowId)
    {
        var store = db.WorkflowStore();
        var workflow = await store.Workflows.Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflowId);
        var draft = new WorkflowVersion(Guid.NewGuid(), workflowId, workflow.CurrentVersion!.VersionNumber + 1,
            workflow.CurrentVersion.DefinitionJson, workflow.CurrentVersion.InputParametersJson,
            workflow.CurrentVersion.OutputParametersJson, OwnerUserId, DateTimeOffset.UtcNow, isPublished: false);
        store.WorkflowVersions.Add(draft);
        workflow.SetDraftVersion(draft, DateTimeOffset.UtcNow);
        await store.SaveChangesAsync();
        db.ClearBoth();
        return draft.Id;
    }

    private static async Task SetWorkflowEnabledAsync(ReeveDbContext db, Guid workflowId, bool enabled)
    {
        var state = await db.WorkflowEnabledStates.SingleAsync(row => row.WorkflowId == workflowId);
        state.SetEnabled(enabled);
        await db.SaveChangesAsync();
        db.ClearBoth();
    }

    private static async Task MarkBindingErrorAsync(ReeveDbContext db, Guid installationId, bool switchedWorkflowOff = true)
    {
        (await db.BlueprintInstallations.SingleAsync(row => row.Id == installationId)).MarkBindingError(switchedWorkflowOff);
        await db.SaveChangesAsync();
        db.ClearBoth();
    }

    private static async Task<bool> WorkflowEnabledAsync(ReeveDbContext db, Guid workflowId)
    {
        db.ClearBoth();
        return await db.WorkflowEnabledStates.AsNoTracking()
            .Where(row => row.WorkflowId == workflowId).Select(row => row.IsEnabled).SingleAsync();
    }

    private static async Task<(BlueprintRepositoryService Service, BlueprintCacheEntry Entry, Guid WorkflowId, Guid InstallationId)>
        InstallAsync(ReeveDbContext db, IObjectStorageProvider provider, string blueprintId,
            IDeviceReferenceSource? probe = null, string? inputParametersJson = null, string? outputParametersJson = null)
    {
        var repo = await SeedRepositoryAsync(db);
        var entry = await SeedCacheEntryAsync(db, provider, repo.Id, blueprintId, "1.0.0",
            BlueprintContentWithThreshold("v1-node", "1.0.0", inputParametersJson: inputParametersJson,
                outputParametersJson: outputParametersJson));
        var service = BuildService(db, provider, probe: probe);

        var installed = await service.InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, blueprintId,
            new InstallBlueprintWithInputsRequest(
                "1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false);
        installed.VersionPublished.Should().BeTrue("the fixture compiles, so the install publishes it after its commit");

        db.ClearBoth();
        var installationId = await db.BlueprintInstallations.AsNoTracking()
            .Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).FirstAsync();
        return (service, entry, installed.WorkflowId, installationId);
    }

    private static int ThresholdOf(string definitionJson) =>
        JsonElement.Parse(definitionJson).GetProperty("nodes").EnumerateArray()
            .Single(n => n.GetProperty("blockTypeId").GetString() == "Math")
            .GetProperty("configuration").GetProperty("threshold").GetInt32();

    private static Task<int> RevisionAsync(ReeveDbContext db, Guid workflowId) =>
        db.WorkflowStore().Workflows.AsNoTracking().Where(w => w.Id == workflowId).Select(w => w.Revision).SingleAsync();

    private static async Task<IAsyncDisposable> HoldWorkflowRowAsync(string connectionString, Guid workflowId)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using (var select = new NpgsqlCommand(
            "SELECT 1 FROM automation.workflows WHERE id = @id FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue("id", workflowId);
            await select.ExecuteScalarAsync();
        }

        return new RowHold(connection, transaction);
    }

    private sealed class RowHold(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await connection.DisposeAsync();
        }
    }

    private static async Task<int[]> LockWaitersAsync(string connectionString, int count, Task running)
    {
        await using var probe = new NpgsqlConnection(connectionString);
        await probe.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var pids = new List<int>();
            await using (var query = new NpgsqlCommand(
                "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", probe))
            await using (var reader = await query.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    pids.Add(reader.GetInt32(0));
            }

            if (pids.Count >= count)
                return [.. pids];
            if (running.IsCompleted)
            {
                await running;
                throw new InvalidOperationException("The re-render finished without waiting on the held workflow row.");
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{pids.Count} of {count} re-renders came to wait on a lock.");
            await Task.Delay(50);
        }
    }

    private static async Task SettleAsync(Task running)
    {
        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(30)));
    }

    private static async Task<IReadOnlyList<string>> RelationsWrittenByAsync(string connectionString, int pid)
    {
        await using var probe = new NpgsqlConnection(connectionString);
        await probe.OpenAsync();
        await using var query = new NpgsqlCommand(
            "SELECT c.relname FROM pg_locks l JOIN pg_class c ON c.oid = l.relation " +
            "WHERE l.pid = @pid AND l.granted AND l.mode = 'RowExclusiveLock' AND c.relkind IN ('r', 'p') ORDER BY 1",
            probe);
        query.Parameters.AddWithValue("pid", pid);
        var relations = new List<string>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            relations.Add(reader.GetString(0));
        return relations;
    }

    internal static string BlueprintContentWithThreshold(string nodeId, string version, bool compiles = true,
        string? inputParametersJson = null, string? outputParametersJson = null, bool withScriptNode = false)
    {
        var configuration = new Dictionary<string, object> { ["threshold"] = "{{input.threshold}}" };
        if (compiles)
        {
            configuration["A"] = 1;
            configuration["B"] = 2;
        }

        var scriptNodes = withScriptNode
            ? new object[] { new { id = "script", blockTypeId = "CSharpScript", position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } } }
            : [];
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new
                {
                    id = "start",
                    blockTypeId = "WorkflowInput",
                    position = new { x = -100, y = 0 },
                    configuration = new { },
                },
                new
                {
                    id = nodeId,
                    blockTypeId = "Math",
                    position = new { x = 0, y = 0 },
                    configuration,
                },
            }.Concat(scriptNodes).ToArray(),
            edges = withScriptNode
                ? new[]
                {
                    new { id = "e_start", sourceNodeId = "start", targetNodeId = nodeId },
                    new { id = "e_script", sourceNodeId = nodeId, targetNodeId = "script" },
                }
                : new[]
                {
                    new { id = "e_start", sourceNodeId = "start", targetNodeId = nodeId },
                },
        });

        var export = new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = $"Threshold Blueprint {version}",
            description = (string?)null,
            definitionJson = SeededWorkflow.WellFormed(definition),
            inputParametersJson,
            outputParametersJson,
            inputs = new[]
            {
                new
                {
                    name = "threshold",
                    label = "Threshold",
                    required = true,
                    selector = new { type = "number", min = 0, max = 1000, step = 1 },
                },
            },
        };

        return JsonSerializer.Serialize(export);
    }

    internal static async Task<BlueprintRepository> SeedRepositoryAsync(ReeveDbContext db)
    {
        await db.SeedUserAsync(OwnerUserId);
        var repo = new BlueprintRepository(
            Guid.NewGuid(), "Test Repo", "https://github.com/owner/blueprints",
            "main", "/", null, true, BlueprintTrustLevel.Community,
            OwnerUserId, DateTimeOffset.UtcNow);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        db.ClearBoth();
        return repo;
    }

    internal static async Task<BlueprintCacheEntry> SeedCacheEntryAsync(
        ReeveDbContext db, IObjectStorageProvider provider,
        Guid repoId, string blueprintId, string version, string content)
    {
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, blueprintId, version,
            ChecksumFor(content), isTampered: false, now);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();
        db.ClearBoth();

        var store = provider.ForCore("blueprint-cache");
        await store.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(content), options: null, CancellationToken.None);
        await store.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = blueprintId, name = blueprintId, version })),
            options: null, CancellationToken.None);
        return entry;
    }

    internal static async Task UpdateCacheEntryAsync(
        ReeveDbContext db, IObjectStorageProvider provider,
        BlueprintCacheEntry entry, string newVersion, string newContent, bool tampered = false)
    {
        var now = new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero);
        var tracked = await db.BlueprintCacheEntries.FirstAsync(e => e.Id == entry.Id);
        tracked.Update(newVersion, ChecksumFor(newContent), isTampered: tampered, now);
        await db.SaveChangesAsync();
        db.ClearBoth();

        var store = provider.ForCore("blueprint-cache");
        await store.PutBytesAsync(tracked.ContentKey, Encoding.UTF8.GetBytes(newContent), options: null, CancellationToken.None);
    }

    private static string ChecksumFor(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static ReeveDbContext OpenSecondContext(ReeveDbContext db)
    {
        var options = TestContextOptions.Plain(db.Database.GetConnectionString()).Options;
        return new ReeveDbContext(options);
    }

    internal static IObjectStorageProvider BuildProvider(ReeveDbContext storageDb)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        var capReader = BackendCapReader.CreateForTests();
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(storageDb, encryptor, capReader);
        return TestObjectStorageProviderHelpers.CreateProvider(backend);
    }

    internal static BlueprintRepositoryService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, IAuditWriter? audit = null,
        IDeviceReferenceSource? probe = null,
        Reeve.Application.Authorization.IAuthorizationService? authorization = null,
        WorkflowBlockRegistry? blocks = null, ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null,
        WorkflowBlockRegistry? compilerBlocks = null, Reeve.Infrastructure.BusinessEvents.IBusinessEvents? events = null)
    {
        var httpClientFactory = Substitute.For<IHttpClientFactory>();

        if (audit is null)
        {
            audit = Substitute.For<IAuditWriter>();
            audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        var clock = new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var entityResolver = Substitute.For<IBlueprintEntityResolver>();
        var bindingValidator = new BlueprintBindingValidator(entityResolver);

        var options = Options.Create(new BlueprintsOptions());
        var authorizationService = authorization ?? Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();

        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var credentialStore = Substitute.For<IRepositoryCredentialStore>();
        var ssrfGuard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);

        var blockRegistry = blocks ?? ScriptPluginBlockFactory.RegistryWith(new MathBlockFactory());
        var workflowService = BuildWorkflowService(db, clock, blockRegistry, codec);

        return new BlueprintRepositoryService(
            db, db.WorkflowStore(), WorkflowContextForTests.SettlementsFor(db, events, sources: probe is null ? [] : [probe]), WorkflowContextForTests.TransactionFor(db),
            workflowService, WorkflowContextForTests.DraftPublisherFor(db, blockRegistry),
            Reeve.Tests.Shared.TestWorkflowCompiler.CompilerOver(db.WorkflowStore(), compilerBlocks ?? blockRegistry),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blockRegistry, codec), audit, clock, httpClientFactory, bindingValidator,
            options, provider, authorizationService, hostPolicy, credentialStore, ssrfGuard,
            Substitute.For<IBlockedEgressRecorder>(), BlueprintAuditScopeFactory.ServingWriter(audit), NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), DeploymentCapabilities.All, blockRegistry, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance,
            WorkflowContextForTests.NamesFor(db));
    }

    internal static WorkflowService BuildWorkflowService(
        ReeveDbContext db, ISystemClock clock, WorkflowBlockRegistry blockRegistry,
        ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null)
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blockRegistry, codec: codec), WorkflowContextForTests.CatalogOver(db, blockRegistry, codec), clock, blockRegistry, auditWriter, WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blockRegistry, codec), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
    }
}
