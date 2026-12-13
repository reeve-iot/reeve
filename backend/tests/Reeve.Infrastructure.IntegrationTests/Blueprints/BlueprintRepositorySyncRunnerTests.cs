using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Bootstrap;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintRepositorySyncRunnerTests
{
    private static readonly Guid OwnerUserId = Guid.NewGuid();

    [Fact]
    public async Task Two_consecutive_cycles_unchanged_upstream_leave_live_cache_intact()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Two_consecutive_cycles_unchanged_upstream_leave_live_cache_intact));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-cycle-1",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };

        var runner = BuildRunner(db, storageDb, handler);

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var afterFirst = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterFirst.Should().ContainSingle("the first cycle must populate the live cache from the changed upstream");
        var firstEntryId = afterFirst[0].Id;

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var afterSecond = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterSecond.Should().ContainSingle(
            "an unchanged upstream must leave the live cache intact — the delete-and-swap must not run on a no-op");
        afterSecond[0].Id.Should().Be(firstEntryId,
            "the live entry must be the SAME row, proving no delete-and-reinsert (swap) happened on the no-op cycle");
    }

    [Fact]
    public async Task Changed_upstream_with_empty_manifest_clears_live_cache()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Changed_upstream_with_empty_manifest_clears_live_cache));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-populated",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };
        var runner = BuildRunner(db, storageDb, handler);

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(1, "the first cycle must populate the live cache");

        handler.CommitSha = "sha-emptied";
        handler.ManifestJson = ManifestWith();
        handler.Files.Clear();

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(0,
                "an empty-but-CHANGED upstream (SHA advanced to a commit with an empty manifest) must swap and empty the live cache");
    }

    [Fact]
    public async Task Unresolvable_sha_leaves_live_cache_intact()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Unresolvable_sha_leaves_live_cache_intact));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-populated",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };
        var runner = BuildRunner(db, storageDb, handler);

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        var afterFirst = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterFirst.Should().ContainSingle("the first cycle must populate the live cache");
        var firstEntryId = afterFirst[0].Id;

        handler.CommitReturnsServerError = true;
        handler.ManifestJson = ManifestWith();
        handler.Files.Clear();

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var afterSecond = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterSecond.Should().ContainSingle(
            "an unresolvable (null) SHA is fail-closed: it must be treated as 'unchanged' so the live cache is never wiped on an unconfirmed change");
        afterSecond[0].Id.Should().Be(firstEntryId,
            "the live entry must be the SAME row — no delete-and-swap may run when the SHA is unresolvable");
    }

    [Fact]
    public async Task Crash_between_row_swap_and_blob_promotion_self_heals_on_next_cycle()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Crash_between_row_swap_and_blob_promotion_self_heals_on_next_cycle));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-v1",
            ManifestJson = ManifestWith(
                ("motion-lights", "1.0.0", "motion-lights.json"),
                ("door-notify", "1.0.0", "door-notify.json")),
            Files =
            {
                ["motion-lights.json"] = WorkflowContent("Motion Lights v1"),
                ["door-notify.json"] = WorkflowContent("Door Notify v1"),
            },
        };

        var runner1 = BuildRunner(db, storageDb, handler, backendDecorator: null, out var provider);
        await runner1.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(2, "the first cycle must populate the live cache from v1");

        var doorContentKey = $"{repo.Id}/door-notify/content";
        var cache = provider.ForCore("blueprint-cache");
        (await ReadTextAsync(cache, doorContentKey))
            .Should().Contain("Door Notify v1", "cycle 1 must have promoted the v1 content blob");

        handler.CommitSha = "sha-v2";
        handler.ManifestJson = ManifestWith(
            ("motion-lights", "1.0.0", "motion-lights.json"),
            ("door-notify", "1.0.0", "door-notify.json"));
        handler.Files["motion-lights.json"] = WorkflowContent("Motion Lights v2");
        handler.Files["door-notify.json"] = WorkflowContent("Door Notify v2");

        var faulted = false;
        var faultOnContentKey = doorContentKey;
        Func<IObjectStorageBackend, IObjectStorageBackend> crashDecorator = inner =>
            new FaultInjectingBackend(inner, (ns, key) =>
            {
                if (!faulted && key == faultOnContentKey)
                {
                    faulted = true;
                    throw new IOException("simulated crash mid blob-promotion (process killed)");
                }
            });

        var runner2 = BuildRunner(db, storageDb, handler, crashDecorator, out _);
        var crash = await Record.ExceptionAsync(() => runner2.RunCycleAsync(CancellationToken.None));
        crash.Should().BeNull(
            "RunCycleAsync swallows the per-repo error, but the promotion for door-notify was aborted");
        faulted.Should().BeTrue("the injected fault must have fired on the door-notify content promotion");

        var runner3 = BuildRunner(db, storageDb, handler, backendDecorator: null, out var provider3);
        await runner3.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var cache3 = provider3.ForCore("blueprint-cache");
        (await ReadTextAsync(cache3, doorContentKey))
            .Should().Contain("Door Notify v2",
                "a committed row must never durably reference stale blob content — the crash between the " +
                "row-swap commit and blob promotion must self-heal on the next cycle (LastCommitSha must " +
                "not advance until promotion completes)");
    }

    [Fact]
    public async Task Generic_host_unchanged_upstream_resolves_unchanged_and_does_not_swap()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Generic_host_unchanged_upstream_resolves_unchanged_and_does_not_swap));
        using var storageDb = OpenSecondContext(db);

        await db.SeedUserAsync(OwnerUserId);
        var repo = new BlueprintRepository(
            Guid.NewGuid(), "Generic Repo", "https://git.example.com/owner/blueprints",
            "main", "/", "https://git.example.com/owner/blueprints/raw/{branch}/{path}", true,
            BlueprintTrustLevel.Community, OwnerUserId, DateTimeOffset.UtcNow);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        db.ClearBoth();

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "unused-for-generic-host",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };
        var runner = BuildRunner(db, storageDb, handler);

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        var afterFirst = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterFirst.Should().ContainSingle("the first cycle must populate the live cache");
        var firstEntryId = afterFirst[0].Id;

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        var afterSecond = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        afterSecond.Should().ContainSingle(
            "an unchanged generic-host upstream must resolve Unchanged — no delete-and-swap may run every cycle");
        afterSecond[0].Id.Should().Be(firstEntryId,
            "the SAME live row must survive, proving the generic-host SHA is a STABLE content identity, not a timestamp");
    }

    [Fact]
    public async Task Removed_blueprint_live_blobs_are_garbage_collected_on_changed_swap()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Removed_blueprint_live_blobs_are_garbage_collected_on_changed_swap));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-two",
            ManifestJson = ManifestWith(
                ("motion-lights", "1.0.0", "motion-lights.json"),
                ("door-notify", "1.0.0", "door-notify.json")),
            Files =
            {
                ["motion-lights.json"] = WorkflowContent("Motion Lights"),
                ["door-notify.json"] = WorkflowContent("Door Notify"),
            },
        };

        var runner = BuildRunner(db, storageDb, handler, backendDecorator: null, out var provider);
        await runner.RunCycleAsync(CancellationToken.None);

        var cache = provider.ForCore("blueprint-cache");
        var doorManifestKey = $"{repo.Id}/door-notify/manifest";
        var doorContentKey = $"{repo.Id}/door-notify/content";
        (await cache.GetBytesAsync(doorContentKey, CancellationToken.None))
            .Should().NotBeNull("cycle 1 must have promoted the door-notify content blob");

        handler.CommitSha = "sha-one-left";
        handler.ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json"));
        handler.Files.Remove("door-notify.json");

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(1, "door-notify's row must be gone after the swap");
        (await cache.GetBytesAsync(doorManifestKey, CancellationToken.None))
            .Should().BeNull("the removed blueprint's live manifest blob must be garbage-collected, not orphaned");
        (await cache.GetBytesAsync(doorContentKey, CancellationToken.None))
            .Should().BeNull("the removed blueprint's live content blob must be garbage-collected, not orphaned");
    }

    [Fact]
    public async Task Unchanged_sha_with_lost_live_rows_rematerializes_the_catalog()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Unchanged_sha_with_lost_live_rows_rematerializes_the_catalog));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-head",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };
        var runner = BuildRunner(db, storageDb, handler, backendDecorator: null, out var provider);

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(1, "the first cycle must populate the live cache");

        var live = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        db.BlueprintCacheEntries.RemoveRange(live);
        await db.SaveChangesAsync();
        db.ClearBoth();

        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id)).LastCommitSha
            .Should().Be("sha-head", "the precondition is a CURRENT SHA over an EMPTY catalog");

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var healed = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        healed.Should().ContainSingle(
            "an unchanged SHA over a LOST live catalog must re-materialise, not short-circuit as Unchanged");

        var cache = provider.ForCore("blueprint-cache");
        (await ReadTextAsync(cache, healed[0].ContentKey))
            .Should().Contain("Motion Lights", "the re-materialised row must have its live content blob promoted");
    }

    [Fact]
    public async Task Unchanged_sha_with_lost_live_blobs_rematerializes_the_catalog()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Unchanged_sha_with_lost_live_blobs_rematerializes_the_catalog));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-head",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };
        var runner = BuildRunner(db, storageDb, handler, backendDecorator: null, out var provider);

        await runner.RunCycleAsync(CancellationToken.None);
        db.ClearBoth();
        var live = await db.BlueprintCacheEntries.SingleAsync(e => e.RepositoryId == repo.Id);

        var cache = provider.ForCore("blueprint-cache");
        await cache.DeleteAsync(live.ManifestKey, CancellationToken.None);
        await cache.DeleteAsync(live.ContentKey, CancellationToken.None);

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        var healed = await db.BlueprintCacheEntries.SingleAsync(e => e.RepositoryId == repo.Id);
        (await ReadTextAsync(cache, healed.ManifestKey))
            .Should().NotBeNull("an unchanged SHA over rows with MISSING blobs must re-promote the blobs");
        (await ReadTextAsync(cache, healed.ContentKey))
            .Should().Contain("Motion Lights",
                "a row whose blob is unreadable is silently skipped by the catalog listing — the sync must heal it");
    }

    [Fact]
    public async Task Manual_sync_with_unchanged_sha_repopulates_a_lost_catalog()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(Manual_sync_with_unchanged_sha_repopulates_a_lost_catalog));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-head",
            ManifestJson = ManifestWith(("motion-lights", "1.0.0", "motion-lights.json")),
            Files = { ["motion-lights.json"] = WorkflowContent("Motion Lights") },
        };

        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        var provider = TestObjectStorageProviderHelpers.CreateProvider(
            new DatabaseObjectStorageBackend(storageDb, encryptor, BackendCapReader.CreateForTests()));
        var service = BuildService(db, provider, handler);

        await service.SyncRepositoryAsync(OwnerUserId, repo.Id, cancellationToken: CancellationToken.None);
        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(1, "the first manual sync must populate the live cache");

        var live = await db.BlueprintCacheEntries.Where(e => e.RepositoryId == repo.Id).ToListAsync();
        db.BlueprintCacheEntries.RemoveRange(live);
        await db.SaveChangesAsync();
        db.ClearBoth();

        await service.SyncRepositoryAsync(OwnerUserId, repo.Id, cancellationToken: CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintCacheEntries.CountAsync(e => e.RepositoryId == repo.Id))
            .Should().Be(1,
                "a manual sync over a LOST catalog must re-materialise it — reporting Success while " +
                "still serving zero blueprints leaves the operator with no way out");
    }

    [Fact]
    public async Task A_rolled_back_cycle_leaves_no_staging_blob_when_storage_shares_the_runners_context()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_rolled_back_cycle_leaves_no_staging_blob_when_storage_shares_the_runners_context));

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-partial",
            ManifestJson = ManifestWith(("alpha", "1.0.0", "alpha.json"), ("beta", "1.0.0", "beta.json")),
            Files = { ["alpha.json"] = WorkflowContent("alpha") },
        };

        var runner = BuildRunner(db, db, handler);

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintRepositoryReleasesStagings.CountAsync(s => s.RepositoryId == repo.Id))
            .Should().Be(0, "the aborted cycle's transaction must roll the staging rows back");

        (await StagingBlobKeysAsync(
            nameof(A_rolled_back_cycle_leaves_no_staging_blob_when_storage_shares_the_runners_context), repo.Id))
            .Should().BeEmpty(
                "alpha's staging blobs were written through the runner's own context, so the rollback that " +
                "removed its row removed them too — rows and blobs abort together");
    }

    [Fact]
    public async Task A_rolled_back_cycle_orphans_the_staging_blob_when_storage_has_its_own_context()
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_rolled_back_cycle_orphans_the_staging_blob_when_storage_has_its_own_context));
        using var storageDb = OpenSecondContext(db);

        var repo = await SeedRepositoryAsync(db);

        var handler = new FakeUpstreamHandler
        {
            CommitSha = "sha-partial",
            ManifestJson = ManifestWith(("alpha", "1.0.0", "alpha.json"), ("beta", "1.0.0", "beta.json")),
            Files = { ["alpha.json"] = WorkflowContent("alpha") },
        };

        var runner = BuildRunner(db, storageDb, handler);

        await runner.RunCycleAsync(CancellationToken.None);

        db.ClearBoth();
        (await db.BlueprintRepositoryReleasesStagings.CountAsync(s => s.RepositoryId == repo.Id))
            .Should().Be(0, "the aborted cycle's transaction must roll the staging rows back either way");

        (await StagingBlobKeysAsync(
            nameof(A_rolled_back_cycle_orphans_the_staging_blob_when_storage_has_its_own_context), repo.Id))
            .Should().BeEquivalentTo(
                new[] { $"staging/{repo.Id}/alpha/content", $"staging/{repo.Id}/alpha/manifest" },
                "a storage context of its own puts the write outside the transaction, so alpha's staging " +
                "blobs survive the rollback that removed their row — the cost of isolating this caller");
    }

    private static async Task<IReadOnlyList<string>> StagingBlobKeysAsync(string databaseName, Guid repositoryId)
    {
        using var reader = await TestDbContextFactory.CreateAsync(databaseName, ensureFresh: false);
        return await reader.ObjectStorageObjects
            .AsNoTracking()
            .Where(o => o.Namespace == "core:blueprint-cache" && o.Key.StartsWith($"staging/{repositoryId}/"))
            .Select(o => o.Key)
            .OrderBy(key => key)
            .ToListAsync();
    }

    private static async Task<string?> ReadTextAsync(IObjectStorage store, string key)
    {
        var bytes = await store.GetBytesAsync(key, CancellationToken.None);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    private static async Task<BlueprintRepository> SeedRepositoryAsync(ReeveDbContext db)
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

    private static string ManifestWith(params (string Id, string Version, string File)[] blueprints)
    {
        var entries = blueprints.Select(b => new
        {
            id = b.Id,
            name = b.Id,
            version = b.Version,
            file = b.File,
            checksum = ChecksumFor(WorkflowContent(b.Id)),
            tags = Array.Empty<string>(),
            author = "Test",
            description = $"Blueprint {b.Id}",
        }).ToArray();

        return JsonSerializer.Serialize(new { schemaVersion = 1, blueprints = entries });
    }

    private static string WorkflowContent(string name) =>
        $$"""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"{{name}}","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}""";

    private static string ChecksumFor(string content)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static ReeveDbContext OpenSecondContext(ReeveDbContext db)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(db.Database.GetConnectionString())
            .Options;
        return new ReeveDbContext(options);
    }

    private static BlueprintRepositorySyncRunner BuildRunner(
        ReeveDbContext db, ReeveDbContext storageDb, FakeUpstreamHandler handler) =>
        BuildRunner(db, storageDb, handler, backendDecorator: null, out _);

    private static BlueprintRepositorySyncRunner BuildRunner(
        ReeveDbContext db, ReeveDbContext storageDb, FakeUpstreamHandler handler,
        Func<IObjectStorageBackend, IObjectStorageBackend>? backendDecorator,
        out IObjectStorageProvider provider)
    {
        provider = ProviderOver(storageDb, backendDecorator);
        var sharedProvider = provider;
        Func<ReeveDbContext, IObjectStorageProvider> unitStorage = ReferenceEquals(db, storageDb)
            ? unitDb => ProviderOver(unitDb, backendDecorator)
            : _ => sharedProvider;

        var service = BuildService(db, provider, handler, unitStorage);

        var scopeFactory = ScopeFactoryFor(db, service, provider);
        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(false);

        return new BlueprintRepositorySyncRunner(
            scopeFactory, safeMode, NullLogger<BlueprintRepositorySyncRunner>.Instance);
    }

    private static IObjectStorageProvider ProviderOver(
        ReeveDbContext storageDb, Func<IObjectStorageBackend, IObjectStorageBackend>? backendDecorator)
    {
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            storageDb, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());
        if (backendDecorator is not null)
            backend = backendDecorator(backend);
        return TestObjectStorageProviderHelpers.CreateProvider(backend);
    }

    private static BlueprintRepositoryService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, FakeUpstreamHandler handler,
        Func<ReeveDbContext, IObjectStorageProvider>? unitStorage = null)
    {
        unitStorage ??= _ => provider;
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));

        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var clock = new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var entityResolver = Substitute.For<IBlueprintEntityResolver>();
        var bindingValidator = new BlueprintBindingValidator(entityResolver);

        var options = Options.Create(new BlueprintsOptions());
        var authorizationService = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();

        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["git.example.com"] }));
        var credentialStore = Substitute.For<IRepositoryCredentialStore>();
        var ssrfGuard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);

        return new BlueprintRepositoryService(
            db, db.WorkflowStore(), Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            WorkflowContextForTests.TransactionFor(db),
            workflowService: null!, draftPublisher: null!, compiler: null!, workflowSecrets: null!, audit, clock, httpClientFactory, bindingValidator,
            options, provider, authorizationService, hostPolicy, credentialStore, ssrfGuard,
            Substitute.For<IBlockedEgressRecorder>(), BlueprintAuditScopeFactory.ServingWriter(audit, () =>
            {
                var unitDb = OpenSecondContext(db);
                return BuildService(unitDb, unitStorage(unitDb), handler, unitStorage);
            }), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []), syncLocks: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);
    }

    private static IServiceScopeFactory ScopeFactoryFor(
        ReeveDbContext db, BlueprintRepositoryService service, IObjectStorageProvider provider)
    {
        var sp = Substitute.For<IServiceProvider>();
        WorkflowContextForTests.ServedBy(sp, db);
        sp.GetService(typeof(BlueprintRepositoryService)).Returns(service);
        sp.GetService(typeof(IObjectStorageProvider)).Returns(provider);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(sp);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    private sealed class FaultInjectingBackend : IObjectStorageBackend
    {
        private readonly IObjectStorageBackend _inner;
        private readonly Action<string, string> _onWrite;

        public FaultInjectingBackend(IObjectStorageBackend inner, Action<string, string> onWrite)
        {
            _inner = inner;
            _onWrite = onWrite;
        }

        public string Name => _inner.Name;
        public long MaxObjectSizeBytes => _inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            _inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) =>
            _inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            _onWrite(ns, key);
            return _inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            _inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) =>
            _inner.EnumerateAsync(ns, ct);
    }

    private sealed class FakeUpstreamHandler : HttpMessageHandler
    {
        public string CommitSha { get; set; } = "sha-default";
        public string ManifestJson { get; set; } = "{\"schemaVersion\":1,\"blueprints\":[]}";
        public bool CommitReturnsServerError { get; set; }
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            if (url.Contains("api.github.com", StringComparison.Ordinal) &&
                url.Contains("/commits/", StringComparison.Ordinal))
            {
                if (CommitReturnsServerError)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(CommitSha),
                });
            }

            if (url.EndsWith("reeve-blueprints.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ManifestJson),
                });
            }

            foreach (var (file, content) in Files)
            {
                if (url.EndsWith(file, StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(content),
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
