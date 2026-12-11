using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.IntegrationTests.Blueprints;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using ReeveWorkflow.Abstractions;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class PostCommitPublishDoorTests
{
    public enum Door
    {
        WorkflowBundleService,
        BlueprintRepositoryService,
        BlueprintMarketplaceService,
        DemoContentBuilder,
    }

    public enum Throwing
    {
        Nothing,
        BlobWrite,
        AuditWrite,
    }

    private const string Publishes = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    [Fact]
    public void Every_type_that_publishes_drafts_after_a_commit_is_a_door_driven_here()
    {
        var publishers = typeof(WorkflowDraftPublisher).Assembly.GetTypes()
            .Where(t => t.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(WorkflowDraftPublisher))))
            .Select(t => t.Name);

        publishers.Should().BeEquivalentTo(
            [.. Enum.GetNames<Door>(), nameof(Reeve.Infrastructure.Blueprints.BlueprintInstaller)],
            "a new caller of the publisher is a new door this class must drive, and the blueprint installer is driven through the BlueprintRepositoryService door that builds it");
    }

    [Theory]
    [InlineData(Door.WorkflowBundleService, Throwing.Nothing)]
    [InlineData(Door.BlueprintRepositoryService, Throwing.Nothing)]
    [InlineData(Door.BlueprintRepositoryService, Throwing.AuditWrite)]
    [InlineData(Door.BlueprintMarketplaceService, Throwing.Nothing)]
    [InlineData(Door.BlueprintMarketplaceService, Throwing.BlobWrite)]
    [InlineData(Door.BlueprintMarketplaceService, Throwing.AuditWrite)]
    [InlineData(Door.DemoContentBuilder, Throwing.Nothing)]
    public async Task A_request_cancelled_at_the_commit_leaves_every_workflow_published_and_the_answer_says_so(
        Door door, Throwing throwing)
    {
        var databaseName = $"post_commit_{door}_{throwing}".ToLowerInvariant();
        var commit = new CancelAtCommit();

        IReadOnlyList<WorkflowSaveOutcome>? answered = null;
        var failure = await Record.ExceptionAsync(async () => answered = door switch
        {
            Door.WorkflowBundleService => await BundleImportAsync(databaseName, commit),
            Door.BlueprintRepositoryService => await BlueprintInstallAsync(databaseName, commit, throwing),
            Door.BlueprintMarketplaceService => await MarketplaceRollbackAsync(databaseName, commit, throwing),
            Door.DemoContentBuilder => await DemoSeedAsync(databaseName, commit),
            _ => throw new ArgumentOutOfRangeException(nameof(door)),
        });

        commit.Cancelled.Should().BeTrue("the request is cancelled the moment the door's transaction commits");
        if (throwing == Throwing.Nothing)
        {
            failure.Should().BeNull("nothing after the commit reads the request's token, so the door still answers");
            answered.Should().NotBeEmpty().And.OnlyContain(o => o == WorkflowSaveOutcome.Published);
        }
        else
        {
            failure.Should().BeOfType<IOException>("the injected step runs, and fails, after the publish");
        }

        await using var reader = await TestDbContextFactory.CreateAsync(databaseName, ensureFresh: false);
        var workflows = await reader.WorkflowStore().Workflows.AsNoTracking().ToListAsync();
        workflows.Should().NotBeEmpty().And.OnlyContain(w => w.CurrentVersionId != null,
            "what the transaction committed is published whatever became of the request");
    }

    private static async Task<IReadOnlyList<WorkflowSaveOutcome>> BundleImportAsync(string databaseName, CancelAtCommit commit)
    {
        using var db = TestDbContextFactory.Create(databaseName, interceptors: [commit]);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["first"] = WorkflowBundleServiceAtomicityTests.Workflow("First"),
            ["second"] = WorkflowBundleServiceAtomicityTests.Workflow("Second"),
        };
        var service = WorkflowBundleServiceAtomicityTests.CreateBundleService(
            db, WorkflowBundleServiceAtomicityTests.CreateWorkflowService(db));

        commit.Arm();
        var result = await service.ImportBundleAsync(userId,
            WorkflowBundleServiceAtomicityTests.BuildBundle(workflows, new Dictionary<string, SceneExportDto>()),
            WorkflowBundleServiceAtomicityTests.BuildImportRequest(workflows, new Dictionary<string, SceneExportDto>()),
            commit.Request);
        return [.. result.Workflows.Select(w => w.Outcome)];
    }

    private static async Task<IReadOnlyList<WorkflowSaveOutcome>> BlueprintInstallAsync(
        string databaseName, CancelAtCommit commit, Throwing throwing)
    {
        using var db = TestDbContextFactory.Create(databaseName, interceptors: [commit]);
        var provider = Storage(databaseName, commit, faults: false);
        var repo = await BlueprintRepositoryServiceUpdateRepairTests.SeedRepositoryAsync(db);
        await BlueprintRepositoryServiceUpdateRepairTests.SeedCacheEntryAsync(db, provider, repo.Id, "post-commit", "1.0.0",
            BlueprintRepositoryServiceUpdateRepairTests.BlueprintContentWithThreshold("math", "1.0.0"));
        var service = BlueprintRepositoryServiceUpdateRepairTests.BuildService(
            db, provider, Audit(throwing == Throwing.AuditWrite));

        commit.Arm();
        var installed = await service.InstallBlueprintAsync(
            BlueprintRepositoryServiceUpdateRepairTests.OwnerUserId, Guid.Empty, repo.Id, "post-commit",
            new InstallBlueprintWithInputsRequest(
                "1.0.0", new Dictionary<string, object?> { ["threshold"] = 10L }, NewName: null, FolderId: null),
            approveScripts: false, commit.Request);
        return [installed.Outcome];
    }

    private static async Task<IReadOnlyList<WorkflowSaveOutcome>> MarketplaceRollbackAsync(
        string databaseName, CancelAtCommit commit, Throwing throwing)
    {
        using var db = TestDbContextFactory.Create(databaseName, interceptors: [commit]);
        var provider = Storage(databaseName, commit, throwing == Throwing.BlobWrite);
        var repoId = await BlueprintRollbackCommitBoundaryTests.SeedRepositoryAsync(db);
        BlueprintRollbackCommitBoundaryTests.SeedPriorInstallWithSnapshot(db, provider, repoId, JsonSerializer.Serialize(new
        {
            schemaVersion = "1", exportedAtUtc = "2026-05-01T00:00:00+00:00", name = "Rolled Back",
            definitionJson = SeededWorkflow.WellFormed(Publishes),
        }));
        db.ClearBoth();
        var service = BlueprintRollbackCommitBoundaryTests.BuildService(db, provider, Audit(throwing == Throwing.AuditWrite));

        commit.Arm();
        var rolledBack = await service.RollbackAsync(BlueprintRollbackCommitBoundaryTests.OwnerUserId, Guid.NewGuid(), repoId,
            BlueprintRollbackCommitBoundaryTests.Slug, "1.0.0", cancellationToken: commit.Request);
        return [rolledBack.Outcome];
    }

    private static async Task<IReadOnlyList<WorkflowSaveOutcome>> DemoSeedAsync(string databaseName, CancelAtCommit commit)
    {
        using var db = TestDbContextFactory.Create(databaseName, ensureCreated: false, interceptors: [commit]);
        await TestDbContextFactory.MigrateEveryChainAsync(db);
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(db);

        commit.Arm();
        await DemoContentBuilderTests.CreateBuilder(db).BuildAsync(target, inventory, rooms, commit.Request);

        db.ClearBoth();
        return [.. (await db.WorkflowStore().Workflows.AsNoTracking().ToListAsync())
            .Select(w => w.CurrentVersionId is null ? WorkflowSaveOutcome.DraftNotJudged : WorkflowSaveOutcome.Published)];
    }

    private static IAuditWriter Audit(bool faults)
    {
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
            faults ? Task.FromException(new IOException("injected audit write failure"))
            : call.Arg<CancellationToken>().IsCancellationRequested ? Task.FromCanceled(call.Arg<CancellationToken>())
            : Task.CompletedTask);
        return audit;
    }

    private static IObjectStorageProvider Storage(string databaseName, CancelAtCommit commit, bool faults)
    {
        var storageDb = TestDbContextFactory.Create(databaseName, ensureFresh: false);
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            storageDb, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());
        return TestObjectStorageProviderHelpers.CreateProvider(new FaultingBackend(backend, () => faults && commit.Armed));
    }

    private sealed class CancelAtCommit : DbTransactionInterceptor
    {
        private readonly CancellationTokenSource request = new();

        public bool Armed { get; private set; }

        public bool Cancelled => request.IsCancellationRequested;

        public CancellationToken Request => request.Token;

        public void Arm() => Armed = true;

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Cancel();

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Cancel();
            return Task.CompletedTask;
        }

        private void Cancel()
        {
            if (Armed)
                request.Cancel();
        }
    }

    private sealed class FaultingBackend(IObjectStorageBackend inner, Func<bool> faults) : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) => inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct) =>
            faults()
                ? Task.FromException(new IOException("injected object-storage write failure"))
                : inner.WriteAsync(ns, key, data, size, sensitive, ct);

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) => inner.EnumerateAsync(ns, ct);
    }
}
