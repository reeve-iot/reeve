using System.Collections.Concurrent;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstallLockContentionTests
{
    public PluginInstallLockContentionTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.contender";

    private static (byte[] Bytes, string Sha) Module()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        return (bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    [Fact]
    public async Task A_spent_budget_refuses_as_install_in_progress_and_leaves_nothing_behind()
    {
        var (bytes, sha) = Module();
        const string DbName = "plugin_install_lock_budget";

        await using var replicaLocks = ClusterLockProvider(DbName);
        using var replica = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(),
            new WasmHotInstallHarnessOptions(LockProvider: replicaLocks, InstallLockWaitSeconds: 1));

        var (repoId, version) = await replica.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, requestedCodes: new[] { PluginPermissions.Cache });

        await using var peer = ClusterLockProvider(DbName);
        var held = await peer.TryAcquireAsync(PluginRepositoryService.InstallLockKey(repoId, PluginTypeId));
        held.Should().NotBeNull();

        var act = () => replica.RepositoryService.InstallAsync(
            replica.AdminUserId, repoId, Request(version), cancellationToken: CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be("install_in_progress",
                "a peer holding the identity's lock is a retryable refusal, not an unmapped exception");

        await using var verify = TestDbContextFactory.Create(DbName, ensureFresh: false);
        (await verify.PluginGrants.CountAsync(g => g.RepositoryId == repoId)).Should().Be(0);
        (await verify.PluginInstallations.CountAsync(i => i.PluginTypeId == PluginTypeId)).Should().Be(0,
            "a refused install must not leave an installation record for a plugin that was never installed");

        await held!.DisposeAsync();
    }

    [Fact]
    public async Task A_faulted_acquire_is_retried_inside_the_budget_instead_of_escaping()
    {
        var (bytes, sha) = Module();
        const string DbName = "plugin_install_lock_fault";

        await using var replicaLocks = ClusterLockProvider(DbName);
        var flaky = new FaultingLockProvider(replicaLocks, faultsBeforeSuccess: 2);
        using var replica = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(),
            new WasmHotInstallHarnessOptions(LockProvider: flaky, InstallLockWaitSeconds: 30));

        var (repoId, version) = await replica.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, requestedCodes: new[] { PluginPermissions.Cache });

        await replica.RepositoryService.InstallAsync(
            replica.AdminUserId, repoId, Request(version), cancellationToken: CancellationToken.None);

        flaky.Faults.Should().Be(2, "both faults must have been absorbed by the poll loop");
        await using var verify = TestDbContextFactory.Create(DbName, ensureFresh: false);
        (await verify.PluginGrants.CountAsync(g => g.RepositoryId == repoId)).Should().Be(1);

        await replica.Manager.StopAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_identity_that_changes_before_the_lock_is_taken_re_keys_onto_the_one_it_installs()
    {
        var (bytes, sha) = Module();
        const string DbName = "plugin_install_lock_rekey";
        const string RewrittenTypeId = "reeve.example.rewritten";

        await using var replicaLocks = ClusterLockProvider(DbName);
        var rewriting = new RewritingLockProvider(replicaLocks, DbName, RewrittenTypeId);
        using var replica = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(RewrittenTypeId),
            new WasmHotInstallHarnessOptions(LockProvider: rewriting, InstallLockWaitSeconds: 30));

        var (repoId, version) = await replica.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, requestedCodes: new[] { PluginPermissions.Cache });
        rewriting.Arm(repoId, version);

        await replica.RepositoryService.InstallAsync(
            replica.AdminUserId, repoId, Request(version), cancellationToken: CancellationToken.None);

        await using var verify = TestDbContextFactory.Create(DbName, ensureFresh: false);
        var grant = await verify.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repoId);
        grant.PluginTypeId.Should().Be(RewrittenTypeId, "the install writes the identity the release carries");
        rewriting.Keys.Last().Should().Be(PluginRepositoryService.InstallLockKey(repoId, RewrittenTypeId),
            "the lock finally held must be the one protecting the row the install actually writes — keeping the "
            + "stale key would let a concurrent install of the new identity take a different lock");

        await replica.Manager.StopAllAsync(CancellationToken.None);
    }

    private static InstallPluginFromRepositoryRequest Request(string version) =>
        new(version, "Contender", IsEnabled: false,
            AcknowledgedAnomalies: new[] { PluginAnomalyCodes.UnsignedInstall },
            GrantedPermissions: new[] { PluginPermissions.Cache });

    private static SharedMutexes ClusterLockProvider(string testDatabaseName) => new(testDatabaseName);

    private static IWasmRuntime RuntimeReportingDriver(string displayName = "Contender")
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns(WasmDescriptorJson.Parse(
                $"{{\"schemaVersion\":\"1.0.0\",\"kind\":\"device-driver\",\"displayName\":\"{displayName}\"}}"));
        return runtime;
    }

    private sealed class FaultingLockProvider(IClusterMutexProvider inner, int faultsBeforeSuccess)
        : IClusterMutexProvider
    {
        public int Faults { get; private set; }

        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            if (Faults < faultsBeforeSuccess)
            {
                Faults++;
                throw new InvalidOperationException("shared lock connection dropped");
            }

            return inner.TryAcquireAsync(lockKey, cancellationToken);
        }
    }

    private sealed class RewritingLockProvider(
        IClusterMutexProvider inner, string testDatabaseName, string rewrittenTypeId) : IClusterMutexProvider
    {
        public ConcurrentQueue<string> Keys { get; } = new();

        private Guid repositoryId;
        private string version = string.Empty;
        private bool armed;

        public void Arm(Guid repoId, string releaseVersion)
        {
            repositoryId = repoId;
            version = releaseVersion;
            armed = true;
        }

        public async Task<IClusterMutex?> TryAcquireAsync(
            string lockKey, CancellationToken cancellationToken = default)
        {
            if (armed)
            {
                armed = false;
                await RewriteManifestAsync(cancellationToken);
            }

            Keys.Enqueue(lockKey);
            return await inner.TryAcquireAsync(lockKey, cancellationToken);
        }

        private async Task RewriteManifestAsync(CancellationToken cancellationToken)
        {
            await using var db = TestDbContextFactory.Create(testDatabaseName, ensureFresh: false);
            var release = await db.PluginRepositoryReleases
                .SingleAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(release.ManifestJson)!.AsObject();
            manifest["pluginTypeId"] = rewrittenTypeId;
            release.Update(
                manifest.ToJsonString(), release.AssetDownloadUrl, release.Sha256,
                release.ReleasedAtUtc, release.IsYanked);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
