using System.Text;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRollbackCommitBoundaryTests
{
    internal const string Slug = "target-bp";

    private const string MarketplaceNamespace = "core:blueprint-marketplace";

    internal static readonly Guid OwnerUserId = Guid.NewGuid();

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_snapshot_write_failing_after_the_commit_surfaces_its_own_failure()
    {
        const string DatabaseName = "blueprint_rollback_snapshot_write_fails_after_commit";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedRepositoryAsync(db);

        var armed = false;
        var provider = ProviderOver(db, (ns, _) =>
        {
            if (armed && ns == MarketplaceNamespace)
                throw new IOException("simulated object-storage failure writing the rollback snapshot");
        });

        SeedPriorInstallWithSnapshot(db, provider, repoId);
        db.ClearBoth();

        var service = BuildService(db, provider);
        armed = true;

        var failure = await Record.ExceptionAsync(
            () => service.RollbackAsync(OwnerUserId, Guid.NewGuid(), repoId, Slug, "1.0.0", cancellationToken: CancellationToken.None));

        failure.Should().BeOfType<IOException>(
            "the snapshot write runs after CommitAsync, so its failure must reach the caller as itself — " +
            "rolling the committed transaction back instead replaces it with a transaction-state error");
    }

    [Fact]
    public async Task A_snapshot_write_failing_after_the_commit_leaves_the_rollback_committed()
    {
        const string DatabaseName = "blueprint_rollback_commit_stands_when_snapshot_write_fails";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedRepositoryAsync(db);

        var armed = false;
        var provider = ProviderOver(db, (ns, _) =>
        {
            if (armed && ns == MarketplaceNamespace)
                throw new IOException("simulated object-storage failure writing the rollback snapshot");
        });

        var prior = SeedPriorInstallWithSnapshot(db, provider, repoId);
        db.ClearBoth();

        var service = BuildService(db, provider);
        armed = true;

        await Record.ExceptionAsync(
            () => service.RollbackAsync(OwnerUserId, Guid.NewGuid(), repoId, Slug, "1.0.0", cancellationToken: CancellationToken.None));

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.BlueprintInstalls.CountAsync(i => i.RepositoryId == repoId && i.Id != prior.Id))
            .Should().Be(1,
                "the rollback's own install row was committed before the snapshot write was attempted, and " +
                "a failure past the commit cannot take it back");
    }

    internal static async Task<Guid> SeedRepositoryAsync(ReeveDbContext db)
    {
        await db.SeedUserAsync(OwnerUserId);

        var repo = new BlueprintRepository(
            Guid.NewGuid(), "Test Repo", "https://github.com/owner/blueprints", "main", "/",
            null, true, BlueprintTrustLevel.Community, OwnerUserId, Now);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        db.ClearBoth();
        return repo.Id;
    }

    internal static BlueprintInstall SeedPriorInstallWithSnapshot(
        ReeveDbContext db, IObjectStorageProvider provider, Guid repoId, string? content = null)
    {
        var install = new BlueprintInstall(Guid.NewGuid(), repoId, Slug, "1.0.0", Now.AddDays(-2), OwnerUserId);
        db.BlueprintInstalls.Add(install);
        db.SaveChanges();

        var blob = JsonSerializer.Serialize(new
        {
            ContentSnapshotJson = content ?? SnapshotContent,
            InputBindingsJson = "{}",
        });

        provider.ForCore("blueprint-marketplace")
            .PutBytesAsync(install.ObjectStorageKey, Encoding.UTF8.GetBytes(blob), options: null)
            .GetAwaiter().GetResult();

        return install;
    }

    private static string SnapshotContent => JsonSerializer.Serialize(new
    {
        schemaVersion = "1",
        exportedAtUtc = "2026-05-01T00:00:00+00:00",
        name = "Rollback Target",
        description = (string?)null,
        definitionJson = SeededWorkflow.StartOnly,
    });

    private static IObjectStorageProvider ProviderOver(ReeveDbContext db, Action<string, string> onWrite)
    {
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            db, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());

        return TestObjectStorageProviderHelpers.CreateProvider(new FaultInjectingBackend(backend, onWrite));
    }

    internal static BlueprintMarketplaceService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, IAuditWriter? audit = null,
        WorkflowBlockRegistry? registry = null, ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec? codec = null)
    {
        var clock = new TestClock(Now);
        var blocks = registry ?? new WorkflowBlockRegistry([], [], true);
        var workflowService = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks, codec: codec), WorkflowContextForTests.CatalogOver(db, blocks, codec), clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, codec), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);

        if (audit is null)
        {
            audit = Substitute.For<IAuditWriter>();
            audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        var options = Options.Create(new BlueprintMarketplaceOptions
        {
            KeepLastVersions = 5,
            MarketplacePageSize = 30,
            RecentUpdatesDays = 30,
        });

        return new BlueprintMarketplaceService(
            db, workflowService, WorkflowContextForTests.DraftPublisherFor(db, blocks, codec), audit, clock, options, provider,
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, blocks);
    }

    private sealed class FaultInjectingBackend(IObjectStorageBackend inner, Action<string, string> onWrite)
        : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) =>
            inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            onWrite(ns, key);
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);
    }
}
