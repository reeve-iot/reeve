using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallLocksAcquireTests : IAsyncDisposable
{
    private const string Version = "1.0.0";
    private const string TypeId = "reeve.example.contender";
    private const string RewrittenTypeId = "reeve.example.rewritten";

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly List<ReeveDbContext> contexts = [];

    public PluginInstallLocksAcquireTests()
    {
        using var seed = NewDb();
        seed.PluginRepositories.Add(new PluginRepository(
            repoId, "registry.example/reeve/contender", "Contender", null, true, PluginRepositoryProvider.Oci,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        seed.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, Version, DateTimeOffset.UnixEpoch, ManifestJson(TypeId),
            "registry.example/reeve/contender@sha256:1111", "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
            false, DateTimeOffset.UnixEpoch));
        seed.SaveChanges();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in contexts)
            await context.DisposeAsync();
    }

    [Fact]
    public async Task A_faulted_acquire_is_retried_inside_the_budget_instead_of_escaping()
    {
        var provider = new ScriptedMutexProvider { FaultsBeforeGrant = 2 };

        await using var held = await Locks(provider, waitSeconds: 30).AcquireInstallLockAsync(repoId, Version, false, CancellationToken.None);

        provider.Faults.Should().Be(2, "both faults are absorbed by the poll loop");
        provider.Keys.Last().Should().Be(PluginInstallLocks.InstallLockKey(repoId, TypeId));
    }

    [Fact]
    public async Task A_spent_budget_refuses_as_install_in_progress()
    {
        var provider = new ScriptedMutexProvider { Granting = false };

        var act = () => Locks(provider, waitSeconds: 0).AcquireInstallLockAsync(repoId, Version, false, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason,
                "a peer holding the identity's lock is a retryable refusal, not an unmapped exception");
    }

    [Fact]
    public async Task An_identity_that_changes_before_the_lock_is_taken_re_keys_onto_the_one_the_release_now_carries()
    {
        var provider = new ScriptedMutexProvider
        {
            BeforeFirstAcquire = () => RewriteManifest(RewrittenTypeId),
        };

        await using var held = await Locks(provider, waitSeconds: 30).AcquireInstallLockAsync(repoId, Version, false, CancellationToken.None);

        provider.Keys.Last().Should().Be(PluginInstallLocks.InstallLockKey(repoId, RewrittenTypeId),
            "the lock finally held must protect the row the install actually writes");
        provider.Keys.Should().Contain(PluginInstallLocks.InstallLockKey(repoId, TypeId));
    }

    private static string ManifestJson(string pluginTypeId) => $$"""
        { "pluginTypeId": "{{pluginTypeId}}", "version": "{{Version}}", "displayName": "Contender", "dllAssetName": "Contender.dll",
          "declared": {{PluginFixtureEntry.DeclaredSection}}, "minSdkVersion": "1.0.0",
          "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1" }
        """;

    private void RewriteManifest(string pluginTypeId)
    {
        using var db = NewDb();
        var release = db.PluginRepositoryReleases.Single(r => r.RepositoryId == repoId && r.Version == Version);
        release.Update(ManifestJson(pluginTypeId), release.AssetDownloadUrl, release.Sha256, release.ReleasedAtUtc, release.IsYanked);
        db.SaveChanges();
    }

    private PluginInstallLocks Locks(IClusterMutexProvider provider, int waitSeconds) =>
        new(NewDb(), provider, NullLogger<PluginRepositoryService>.Instance, new PluginsOptions { InstallLockWaitSeconds = waitSeconds });

    private ReeveDbContext NewDb()
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(dbName).Options);
        contexts.Add(db);
        return db;
    }

    private sealed class ScriptedMutexProvider : IClusterMutexProvider
    {
        private bool firstAcquire = true;

        public int FaultsBeforeGrant { get; init; }

        public bool Granting { get; init; } = true;

        public Action? BeforeFirstAcquire { get; init; }

        public int Faults { get; private set; }

        public List<string> Keys { get; } = [];

        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            Keys.Add(lockKey);
            if (firstAcquire)
            {
                firstAcquire = false;
                BeforeFirstAcquire?.Invoke();
            }

            if (Faults < FaultsBeforeGrant)
            {
                Faults++;
                throw new InvalidOperationException("shared lock connection dropped");
            }

            return Task.FromResult<IClusterMutex?>(Granting ? Substitute.For<IClusterMutex>() : null);
        }
    }
}
