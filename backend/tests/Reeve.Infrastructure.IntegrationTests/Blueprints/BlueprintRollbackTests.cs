using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Tests.Shared;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;
using Updates = Reeve.Infrastructure.IntegrationTests.Blueprints.BlueprintRepositoryServiceUpdateRepairTests;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRollbackTests
{
    private const string Slug = "rollback-bp";

    private const string MarketplaceNamespace = "core:blueprint-marketplace";

    private static Guid User => Updates.OwnerUserId;

    [Fact]
    public async Task After_a_rollback_the_same_workflow_runs_the_old_version_with_the_installations_values()
    {
        using var home = await Home.CreateAsync("rollback_runs_old_version");
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);

        var answer = await home.RollbackAsync();

        answer.WorkflowId.Should().Be(workflowId);
        answer.FromVersion.Should().Be("2.0.0");
        answer.ToVersion.Should().Be("1.0.0");
        answer.Outcome.Should().Be(WorkflowSaveOutcome.Published);
        answer.DroppedSecrets.Should().BeEmpty();
        var current = await home.CurrentVersionAsync(workflowId);
        current.Id.Should().Be(answer.VersionId!.Value);
        current.VersionNumber.Should().Be(answer.VersionNumber!.Value);
        current.DefinitionJson.Should().Contain("v1-node").And.NotContain("v2-node").And.NotContain("999");
        (await home.Db.WorkflowStore().Workflows.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Both_screens_show_only_the_version_the_installation_was_rolled_back_to()
    {
        using var home = await Home.CreateAsync("rollback_screens");
        var (_, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);

        await home.RollbackAsync();

        home.Db.ClearBoth();
        var installed = (await home.Marketplace.GetInstalledBlueprintsAsync(User)).Should().ContainSingle().Subject;
        installed.InstalledVersion.Should().Be("1.0.0");
        var details = await home.Service.GetBlueprintDetailsAsync(home.RepoId, Slug, User);
        details.InstalledVersion.Should().Be("1.0.0");
        details.UpdateAvailable.Should().BeTrue();
        (await home.Service.GetInstallationsAsync(User)).Should().ContainSingle()
            .Which.InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Uninstalling_after_a_rollback_removes_the_workflow_that_was_rolled_back()
    {
        using var home = await Home.CreateAsync("rollback_uninstall");
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);
        await home.RollbackAsync();
        home.Db.ClearBoth();

        var answer = await home.Marketplace.UninstallAsync(User, home.RepoId, Slug, deleteWorkflow: true);

        answer.DeletedWorkflowIds.Should().Equal(workflowId);
        home.Db.ClearBoth();
        (await home.Db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Uninstalling_a_blueprint_removes_the_switch_only_with_the_workflow(bool deleteWorkflow)
    {
        using var home = await Home.CreateAsync("uninstall_switch_" + deleteWorkflow);
        var (installed, _) = await home.InstallAsync(10);
        var other = SeededWorkflow.New(Guid.NewGuid(), "Other", null, "{}", null, null, true, User, DateTimeOffset.UtcNow);
        await home.Db.SeedWorkflowAsync(other);
        home.Db.WorkflowEnabledStates.Add(new WorkflowEnabledState(other.Id, false));
        await home.Db.SaveChangesAsync();
        home.Db.ClearBoth();

        await home.Marketplace.UninstallAsync(User, home.RepoId, Slug, deleteWorkflow);

        (await home.Db.WorkflowEnabledStates.AsNoTracking().Select(state => state.WorkflowId).ToListAsync())
            .Should().BeEquivalentTo(deleteWorkflow ? [other.Id] : new[] { installed, other.Id });
    }

    [Fact]
    public async Task Only_the_named_installation_is_rolled_back()
    {
        using var home = await Home.CreateAsync("rollback_two_installations");
        var (firstWorkflow, first) = await home.InstallAsync(10);
        var (secondWorkflow, second) = await home.InstallAsync(30);
        await home.UpdateAsync(first);
        await home.UpdateAsync(second);
        var untouched = await home.CurrentVersionAsync(secondWorkflow);

        await home.RollbackAsync(installationId: first);

        var rolledBack = await home.CurrentVersionAsync(firstWorkflow);
        rolledBack.DefinitionJson.Should().Contain("v1-node").And.Contain("10").And.NotContain("30");
        (await home.CurrentVersionAsync(secondWorkflow)).Id.Should().Be(untouched.Id);
        (await home.VersionOfAsync(first)).Should().Be("1.0.0");
        (await home.VersionOfAsync(second)).Should().Be("2.0.0");
    }

    [Fact]
    public async Task A_request_that_names_no_installation_is_refused_when_there_are_several()
    {
        using var home = await Home.CreateAsync("rollback_ambiguous");
        var (_, first) = await home.InstallAsync(10);
        var (_, second) = await home.InstallAsync(30);
        await home.UpdateAsync(first);
        await home.UpdateAsync(second);

        var act = () => home.RollbackAsync();

        (await act.Should().ThrowAsync<BlueprintRollbackInstallationRequiredException>())
            .Which.Message.Should().Contain("installationId");
        (await home.VersionOfAsync(first)).Should().Be("2.0.0");
        (await home.VersionOfAsync(second)).Should().Be("2.0.0");
    }

    [Fact]
    public async Task An_installation_of_another_blueprint_or_another_user_is_not_found()
    {
        using var home = await Home.CreateAsync("rollback_foreign_installation");
        var (_, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);

        var otherBlueprint = () => home.Service.RollbackInstallationAsync(
            User, Guid.Empty, home.RepoId, "other-bp", new BlueprintRollbackRequest("1.0.0", installationId));
        var otherUser = () => home.Service.RollbackInstallationAsync(
            Guid.NewGuid(), Guid.Empty, home.RepoId, Slug, new BlueprintRollbackRequest("1.0.0", installationId));

        await otherBlueprint.Should().ThrowAsync<BlueprintInstallationNotFoundException>();
        await otherUser.Should().ThrowAsync<BlueprintInstallationNotFoundException>();
        (await home.VersionOfAsync(installationId)).Should().Be("2.0.0");
    }

    [Fact]
    public async Task A_version_only_another_user_installed_is_not_found()
    {
        using var home = await Home.CreateAsync("rollback_foreign_version");
        var (_, installationId) = await home.InstallAsync(10);
        var other = Guid.NewGuid();
        await home.Db.SeedUserAsync(other);
        await home.RecordStoredCopyAsync("0.5.0", Updates.BlueprintContentWithThreshold("v0-node", "0.5.0"), other);

        var act = () => home.RollbackAsync("0.5.0");

        await act.Should().ThrowAsync<BlueprintRollbackVersionNotFoundException>();
        (await home.VersionOfAsync(installationId)).Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_version_without_a_stored_copy_is_refused_and_changes_nothing()
    {
        using var home = await Home.CreateAsync("rollback_no_stored_copy");
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);
        var before = await home.CurrentVersionAsync(workflowId);
        home.Db.BlueprintInstalls.Add(new BlueprintInstall(
            Guid.NewGuid(), home.RepoId, Slug, "0.5.0", DateTimeOffset.UtcNow, User));
        await home.Db.SaveChangesAsync();

        var act = () => home.RollbackAsync("0.5.0");

        await act.Should().ThrowAsync<BlueprintTamperedOrUnavailableException>();
        (await home.CurrentVersionAsync(workflowId)).Id.Should().Be(before.Id);
        (await home.VersionOfAsync(installationId)).Should().Be("2.0.0");
    }

    [Fact]
    public async Task A_rollback_to_the_installed_version_keeps_the_workflow_and_adds_no_history()
    {
        using var home = await Home.CreateAsync("rollback_same_version");
        var (workflowId, _) = await home.InstallAsync(10);
        var before = await home.CurrentVersionAsync(workflowId);
        var rows = await home.Db.BlueprintInstalls.CountAsync();

        var answer = await home.RollbackAsync();

        answer.Outcome.Should().Be(WorkflowSaveOutcome.Unchanged);
        answer.VersionId.Should().BeNull();
        (await home.CurrentVersionAsync(workflowId)).Id.Should().Be(before.Id);
        (await home.Db.BlueprintInstalls.CountAsync()).Should().Be(rows);
    }

    [Fact]
    public async Task A_rollback_overwrites_what_was_changed_by_hand_in_the_workflow()
    {
        using var home = await Home.CreateAsync("rollback_hand_edit");
        var (workflowId, _) = await home.InstallAsync(10);
        await home.EditByHandAsync(workflowId);

        await home.RollbackAsync();

        (await home.CurrentVersionAsync(workflowId)).DefinitionJson.Should().Contain("v1-node").And.NotContain("hand-node");
    }

    [Fact]
    public async Task A_rollback_over_a_draft_needs_the_discard_confirmed()
    {
        using var home = await Home.CreateAsync("rollback_draft");
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);
        await home.AddDraftAsync(workflowId);

        var refused = () => home.RollbackAsync();

        await refused.Should().ThrowAsync<BlueprintWorkflowDraftWouldBeDiscardedException>();
        (await home.VersionOfAsync(installationId)).Should().Be("2.0.0");

        await home.RollbackAsync(discardDraft: true);

        (await home.VersionOfAsync(installationId)).Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_rollback_that_needs_a_value_the_installation_lacks_describes_the_input()
    {
        using var home = await Home.CreateAsync("rollback_missing_value");
        var (_, installationId) = await home.InstallAsync(10);
        await home.RecordStoredCopyAsync("0.5.0", ContentNeedingDelay(), User);

        var act = () => home.RollbackAsync("0.5.0");

        var refused = (await act.Should().ThrowAsync<BlueprintRollbackInputsRequiredException>()).Which;
        refused.InputNames.Should().Equal("delay");
        var described = JsonNode.Parse(refused.InputsSchemaJson)!.AsArray().Should().ContainSingle().Subject!;
        described["name"]!.GetValue<string>().Should().Be("delay");
        described["label"]!.GetValue<string>().Should().Be("Delay");
        (await home.VersionOfAsync(installationId)).Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_rollback_takes_the_missing_value_from_the_request_and_stores_it_with_the_installation()
    {
        using var home = await Home.CreateAsync("rollback_supplied_value");
        var (_, installationId) = await home.InstallAsync(10);
        await home.RecordStoredCopyAsync("0.5.0", ContentNeedingDelay(), User);

        await home.RollbackAsync("0.5.0", inputBindings: Values("delay", 5));

        (await home.VersionOfAsync(installationId)).Should().Be("0.5.0");
        var stored = JsonNode.Parse(await home.BindingsOfAsync(installationId))!;
        stored["delay"]!.GetValue<int>().Should().Be(5);
        stored["threshold"]!.GetValue<int>().Should().Be(10);
    }

    [Fact]
    public async Task A_rollback_asks_again_for_a_value_the_old_version_refuses()
    {
        using var home = await Home.CreateAsync("rollback_refused_value");
        var (_, installationId) = await home.InstallAsync(10);

        var act = () => home.RollbackAsync(inputBindings: Values("threshold", "warm"));

        (await act.Should().ThrowAsync<BlueprintRollbackInputsRequiredException>())
            .Which.InputNames.Should().Equal("threshold");
        JsonNode.Parse(await home.BindingsOfAsync(installationId))!["threshold"]!.GetValue<int>().Should().Be(10);
    }

    private static Dictionary<string, object?> Values(string name, object value) =>
        new() { [name] = JsonSerializer.SerializeToElement(value) };

    private static string ContentNeedingDelay()
    {
        var content = JsonNode.Parse(Updates.BlueprintContentWithThreshold("v0-node", "0.5.0"))!;
        content["inputs"]!.AsArray().Add(JsonNode.Parse(
            """{"name":"delay","label":"Delay","required":true,"selector":{"type":"number"}}"""));
        return content.ToJsonString();
    }

    [Fact]
    public async Task A_community_script_needs_approval_and_the_scripting_permission()
    {
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([]));
        using var home = await Home.CreateAsync("rollback_scripts", authorization);
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.RecordStoredCopyAsync(
            "0.5.0", Updates.BlueprintContentWithThreshold("v0-node", "0.5.0", withScriptNode: true), User);
        var before = await home.CurrentVersionAsync(workflowId);

        var withoutPermission = () => home.RollbackAsync("0.5.0", approveScripts: true);
        await withoutPermission.Should().ThrowAsync<WorkflowScriptingPermissionException>();

        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.WorkflowsScripting]));
        var withoutApproval = () => home.RollbackAsync("0.5.0");
        await withoutApproval.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>();
        (await home.CurrentVersionAsync(workflowId)).Id.Should().Be(before.Id);

        await home.RollbackAsync("0.5.0", approveScripts: true);

        (await home.VersionOfAsync(installationId)).Should().Be("0.5.0");
    }

    [Fact]
    public async Task A_failing_snapshot_write_leaves_the_installation_and_its_workflow_as_they_were()
    {
        using var home = await Home.CreateAsync("rollback_snapshot_fails");
        var (workflowId, installationId) = await home.InstallAsync(10);
        await home.UpdateAsync(installationId);
        var before = await home.CurrentVersionAsync(workflowId);
        var rows = await home.Db.BlueprintInstalls.CountAsync();
        home.FailSnapshotWrites = true;

        var act = () => home.RollbackAsync();

        await act.Should().ThrowAsync<IOException>();
        (await home.CurrentVersionAsync(workflowId)).Id.Should().Be(before.Id);
        (await home.VersionOfAsync(installationId)).Should().Be("2.0.0");
        (await home.Db.BlueprintInstalls.CountAsync()).Should().Be(rows);
    }

    private sealed class Home : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

        private readonly ReeveDbContext storageDb;
        private readonly IObjectStorageProvider provider;
        private BlueprintCacheEntry entry = null!;

        private Home(ReeveDbContext db, Reeve.Application.Authorization.IAuthorizationService? authorization)
        {
            Db = db;
            storageDb = Updates.OpenSecondContext(db);
            provider = TestObjectStorageProviderHelpers.CreateProvider(new FailingSnapshots(
                new DatabaseObjectStorageBackend(
                    storageDb, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests()),
                () => FailSnapshotWrites));
            Service = Updates.BuildService(db, provider, authorization: authorization);
            Marketplace = new BlueprintMarketplaceService(
                db, Updates.BuildWorkflowService(db, new TestClock(Now), ScriptPluginBlockFactory.RegistryWith(new MathBlockFactory())),
                Substitute.For<IAuditWriter>(), new TestClock(Now), Options.Create(new BlueprintMarketplaceOptions()),
                provider, new IndexesConfigFromRows(db));
        }

        public ReeveDbContext Db { get; }

        public BlueprintRepositoryService Service { get; }

        public BlueprintMarketplaceService Marketplace { get; }

        public Guid RepoId { get; private set; }

        public bool FailSnapshotWrites { get; set; }

        public static async Task<Home> CreateAsync(
            string database, Reeve.Application.Authorization.IAuthorizationService? authorization = null)
        {
            var home = new Home(await TestDbContextFactory.CreateAsync(database), authorization);
            home.RepoId = (await Updates.SeedRepositoryAsync(home.Db)).Id;
            var content = Updates.BlueprintContentWithThreshold("v1-node", "1.0.0");
            home.entry = await Updates.SeedCacheEntryAsync(home.Db, home.provider, home.RepoId, Slug, "1.0.0", content);
            await home.RecordStoredCopyAsync("1.0.0", content, User);
            return home;
        }

        public async Task<(Guid WorkflowId, Guid InstallationId)> InstallAsync(long threshold)
        {
            var installed = await Service.InstallBlueprintAsync(
                User, Guid.Empty, RepoId, Slug,
                new InstallBlueprintWithInputsRequest(
                    entry.Version, new Dictionary<string, object?> { ["threshold"] = threshold }, NewName: null, FolderId: null),
                approveScripts: false);
            Db.ClearBoth();
            var installationId = await Db.BlueprintInstallations.AsNoTracking()
                .Where(i => i.WorkflowId == installed.WorkflowId).Select(i => i.Id).SingleAsync();
            return (installed.WorkflowId, installationId);
        }

        public async Task RecordStoredCopyAsync(string version, string content, Guid userId)
        {
            await Marketplace.RecordInstallAsync(RepoId, Slug, version, content, """{"threshold":999}""", userId);
            Db.ClearBoth();
        }

        public async Task UpdateAsync(Guid installationId)
        {
            if (await Db.BlueprintCacheEntries.AsNoTracking().AnyAsync(e => e.Id == entry.Id && e.Version == "1.0.0"))
                await Updates.UpdateCacheEntryAsync(
                    Db, provider, entry, "2.0.0", Updates.BlueprintContentWithThreshold("v2-node", "2.0.0"));
            await Service.UpdateInstallationAsync(User, Guid.Empty, installationId);
            Db.ClearBoth();
        }

        public async Task<BlueprintRollbackResponse> RollbackAsync(
            string version = "1.0.0", Guid? installationId = null, bool approveScripts = false, bool discardDraft = false,
            IReadOnlyDictionary<string, object?>? inputBindings = null)
        {
            Db.ClearBoth();
            return await Service.RollbackInstallationAsync(
                User, Guid.Empty, RepoId, Slug, new BlueprintRollbackRequest(version, installationId, inputBindings),
                approveScripts, discardDraft);
        }

        public async Task<WorkflowVersion> CurrentVersionAsync(Guid workflowId)
        {
            Db.ClearBoth();
            return await Db.WorkflowStore().Workflows.AsNoTracking()
                .Where(w => w.Id == workflowId).Select(w => w.CurrentVersion!).SingleAsync();
        }

        public async Task<string> VersionOfAsync(Guid installationId)
        {
            Db.ClearBoth();
            return await Db.BlueprintInstallations.AsNoTracking()
                .Where(i => i.Id == installationId).Select(i => i.InstalledVersion).SingleAsync();
        }

        public async Task<string> BindingsOfAsync(Guid installationId)
        {
            Db.ClearBoth();
            return await Db.BlueprintInstallations.AsNoTracking()
                .Where(i => i.Id == installationId).Select(i => i.InputBindingsJson).SingleAsync();
        }

        public async Task EditByHandAsync(Guid workflowId) =>
            await AddVersionAsync(workflowId, published: true, definition => definition.Replace("v1-node", "hand-node"));

        public async Task AddDraftAsync(Guid workflowId) =>
            await AddVersionAsync(workflowId, published: false, definition => definition);

        private async Task AddVersionAsync(Guid workflowId, bool published, Func<string, string> change)
        {
            Db.ClearBoth();
            var store = Db.WorkflowStore();
            var workflow = await store.Workflows.Include(w => w.CurrentVersion).SingleAsync(w => w.Id == workflowId);
            var current = workflow.CurrentVersion!;
            var version = new WorkflowVersion(
                Guid.NewGuid(), workflowId, current.VersionNumber + 1, change(current.DefinitionJson),
                current.InputParametersJson, current.OutputParametersJson, User, Now, isPublished: published,
                publishedAtUtc: published ? Now : null);
            store.WorkflowVersions.Add(version);
            if (published)
                workflow.SetCurrentVersion(version, Now);
            else
                workflow.SetDraftVersion(version, Now);
            await store.SaveChangesAsync();
            Db.ClearBoth();
        }

        public void Dispose()
        {
            storageDb.Dispose();
            Db.Dispose();
        }
    }

    private sealed class FailingSnapshots(IObjectStorageBackend inner, Func<bool> failing) : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) =>
            inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct) =>
            failing() && ns == MarketplaceNamespace
                ? Task.FromException(new IOException("simulated object-storage failure"))
                : inner.WriteAsync(ns, key, data, size, sensitive, ct);

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);
    }
}
