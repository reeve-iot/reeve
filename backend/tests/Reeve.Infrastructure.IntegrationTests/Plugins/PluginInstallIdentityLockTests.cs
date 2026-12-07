using System.Collections.Concurrent;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstallIdentityLockTests
{
    public PluginInstallIdentityLockTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private const string PluginTypeId = "reeve.example.racer";

    [Fact]
    public async Task Two_replicas_installing_different_versions_of_one_type_leave_one_grant_at_the_version_that_finished_last()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        const string DbName = "plugin_install_identity_lock";

        var rendezvous = new InstallRendezvous(parties: 2, TimeSpan.FromSeconds(2));

        await using var lockProviderA = ClusterLockProvider(DbName);
        await using var lockProviderB = ClusterLockProvider(DbName);

        using var replicaA = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(),
            new WasmHotInstallHarnessOptions(
                LockProvider: lockProviderA,
                DecorateConfigWrite: inner => new RendezvousConfigWrite(inner, rendezvous)));
        using var replicaB = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(),
            new WasmHotInstallHarnessOptions(
                EnsureFreshDatabase: false,
                LockProvider: lockProviderB,
                DecorateConfigWrite: inner => new RendezvousConfigWrite(inner, rendezvous)));

        var (repoId, _) = await replicaA.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, version: "1.0.0", requestedCodes: new[] { PluginPermissions.Cache });
        await replicaA.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, version: "2.0.0", repoId: repoId,
            requestedCodes: new[] { PluginPermissions.Cache });
        var instanceId = await replicaA.SeedInstanceAsync(PluginTypeId, "Racer", isEnabled: false);

        var completed = new ConcurrentQueue<string>();
        var failures = await Task.WhenAll(
            InstallAsync(replicaA, repoId, "1.0.0", instanceId, completed),
            InstallAsync(replicaB, repoId, "2.0.0", instanceId, completed));

        failures.Should().NotBeEmpty().And.AllSatisfy(failure => failure.Should().BeNull(
            "two concurrent installs of one plugin type must serialise; racing them into the grant's "
            + "(RepositoryId, PluginTypeId) unique index surfaces as a 23505 the operator sees as a 500"));

        await using var verify = TestDbContextFactory.Create(DbName, ensureFresh: false);
        var grants = await verify.PluginGrants.AsNoTracking().Where(g => g.RepositoryId == repoId).ToListAsync();
        grants.Should().ContainSingle("the two installs share ONE (repository, plugin type) grant row");
        grants[0].InstalledVersion.Should().Be(completed.Last(),
            "serialised installs leave the version of whichever one finished LAST — a torn or earlier version "
            + "means the pair interleaved");
        (await verify.PluginInstances.AsNoTracking().CountAsync(p => p.PluginTypeId == PluginTypeId))
            .Should().Be(1, "both installs share the operator's one instance row; neither may mint another");

        await replicaA.Manager.StopAllAsync(CancellationToken.None);
        await replicaB.Manager.StopAllAsync(CancellationToken.None);
    }

    [Fact]
    public async Task The_install_lock_lives_in_postgres_where_a_peer_replica_can_see_it()
    {
        var bytes = WasmHotInstallHarness.MinimalValidWasmModuleBytes();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        const string DbName = "plugin_install_identity_lock_reach";

        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var lockProvider = ClusterLockProvider(DbName);
        using var replica = await WasmHotInstallHarness.CreateAsync(
            DbName, bytes, RuntimeReportingDriver(),
            new WasmHotInstallHarnessOptions(
                LockProvider: lockProvider,
                DecorateConfigWrite: inner => new ParkingConfigWrite(inner, parked, release)));

        var (repoId, _) = await replica.SeedWasmReleaseAsync(
            PluginTypeId, "plugin.wasm", sha, version: "1.0.0", requestedCodes: new[] { PluginPermissions.Cache });
        var instanceId = await replica.SeedInstanceAsync(PluginTypeId, "Racer", isEnabled: false);

        var install = InstallAsync(replica, repoId, "1.0.0", instanceId, new ConcurrentQueue<string>());
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await using var peer = ClusterLockProvider(DbName);
        var lockKey = PluginRepositoryService.InstallLockKey(repoId, PluginTypeId);
        try
        {
            (await peer.TryAcquireAsync(lockKey)).Should().BeNull(
                "an install in flight must hold its identity's lock in Postgres, where another replica contends for it");
        }
        finally
        {
            release.TrySetResult();
        }

        (await install).Should().BeNull("the parked install must still complete normally");

        var afterInstall = await peer.TryAcquireAsync(lockKey);
        afterInstall.Should().NotBeNull("a finished install must release the identity's lock");
        await afterInstall!.DisposeAsync();

        await replica.Manager.StopAllAsync(CancellationToken.None);
    }

    private static async Task<Exception?> InstallAsync(
        WasmHotInstallHarness replica, Guid repoId, string version, Guid instanceId, ConcurrentQueue<string> completed)
    {
        try
        {
            await replica.RepositoryService.InstallAsync(
                replica.AdminUserId, repoId,
                new InstallPluginFromRepositoryRequest(
                    version, "Racer", IsEnabled: false,
                    Config: new Dictionary<string, string> { ["seed"] = version },
                    AcknowledgedAnomalies: new[] { PluginAnomalyCodes.UnsignedInstall },
                    GrantedPermissions: new[] { PluginPermissions.Cache },
                    InstanceId: instanceId),
                cancellationToken: CancellationToken.None);
            completed.Enqueue(version);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static SharedMutexes ClusterLockProvider(string testDatabaseName) => new(testDatabaseName);

    private static IWasmRuntime RuntimeReportingDriver()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns(WasmDescriptorJson.Parse(
                "{\"schemaVersion\":\"1.0.0\",\"kind\":\"device-driver\",\"displayName\":\"Racer\"}"));
        return runtime;
    }

    private sealed class InstallRendezvous(int parties, TimeSpan timeout)
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public async Task ArriveAsync()
        {
            if (Interlocked.Increment(ref arrived) >= parties)
            {
                all.TrySetResult();
            }

            await Task.WhenAny(all.Task, Task.Delay(timeout));
        }
    }

    private sealed class RendezvousConfigWrite(IInstanceConfigWriteCoordinator inner, InstallRendezvous rendezvous)
        : IInstanceConfigWriteCoordinator
    {
        public async Task ExecuteAsync(
            Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            await inner.ExecuteAsync(instanceId, write, cancellationToken);
            await rendezvous.ArriveAsync();
        }
    }

    private sealed class ParkingConfigWrite(
        IInstanceConfigWriteCoordinator inner, TaskCompletionSource parked, TaskCompletionSource release)
        : IInstanceConfigWriteCoordinator
    {
        public async Task ExecuteAsync(
            Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
        {
            await inner.ExecuteAsync(instanceId, write, cancellationToken);
            parked.TrySetResult();
            await release.Task;
        }
    }
}
