using System.Formats.Tar;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginReleaseInstallerOperationTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string PluginTypeId = "reeve.example.racer";

    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string root = Path.Combine(Path.GetTempPath(), "reeve-install-operation-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, byte[]> layers = [];
    private readonly List<IDisposable> disposables = [];
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 12, 30, 0, TimeSpan.Zero));
    private readonly ScriptedPool pool = new();
    private Func<CancellationToken, Task> onDownload = _ => Task.CompletedTask;

    private static readonly EphemeralDataProtectionProvider DataProtection = new();

    public void Dispose()
    {
        foreach (var disposable in disposables)
            disposable.Dispose();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task A_second_install_of_the_type_is_refused_while_the_first_one_downloads()
    {
        var rig = await RigAsync();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        onDownload = async _ =>
        {
            downloading.TrySetResult();
            await proceed.Task;
        };

        var first = InstallAsync(rig, "1.0.0");
        await downloading.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = () => InstallAsync(rig, "2.0.0");

        (await second.Should().ThrowAsync<PluginOperationRunningException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        proceed.SetResult();
        await first;
        (await StateAsync(rig)).Should().Be(new Installed("1.0.0", "1.0.0", "1.0.0"));
        (await OperationsAsync(rig)).Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.Done);
    }

    [Fact]
    public async Task A_build_the_pool_refuses_changes_nothing_and_a_later_attempt_asks_the_pool_again()
    {
        var rig = await RigAsync();
        await InstallAsync(rig, "1.0.0");
        pool.Answer = _ => throw PooledPluginCallException.OfVerification(PluginCallCodes.TypeNotFound, "The assembly holds no plugin.");

        var refused = () => InstallAsync(rig, "2.0.0");

        (await refused.Should().ThrowAsync<PluginInstallFailedException>()).Which.Should().Match<PluginInstallFailedException>(
            failure => failure.Reason == PluginCallCodes.TypeNotFound && failure.Message == "The assembly holds no plugin.");
        (await StateAsync(rig)).Should().Be(new Installed("1.0.0", "1.0.0", "1.0.0"));
        (await OperationsAsync(rig)).Last().Should().Match<PluginOperation>(operation =>
            operation.Phase == PluginOperationPhase.Failed
            && operation.ReasonCode == PluginCallCodes.TypeNotFound
            && operation.Reason == "The assembly holds no plugin.");

        pool.Answer = _ => Task.CompletedTask;
        await InstallAsync(rig, "2.0.0");

        (await StateAsync(rig)).Should().Be(new Installed("2.0.0", "2.0.0", "2.0.0"));
        pool.Steps.TakeLast(2).Should().Equal("forget", "ensure default 2.0.0");
    }

    [Fact]
    public async Task A_silent_pool_lets_a_first_install_through_and_stops_an_update()
    {
        var rig = await RigAsync();
        pool.Answer = _ => throw new TimeoutException("The pool did not answer.");

        await InstallAsync(rig, "1.0.0");
        var update = () => InstallAsync(rig, "2.0.0");

        (await update.Should().ThrowAsync<PluginInstallFailedException>()).Which.Should().Match<PluginInstallFailedException>(
            failure => failure.Reason == PluginInstallFailedException.InstallPoolNotAnsweringReason
                && failure.Message == "The plugin pool does not answer. Nothing was changed. Try again.");
        (await StateAsync(rig)).Should().Be(new Installed("1.0.0", "1.0.0", "1.0.0"));
        (await OperationsAsync(rig)).Select(operation => operation.Phase)
            .Should().Equal(PluginOperationPhase.Done, PluginOperationPhase.Failed);
    }

    [Fact]
    public async Task A_request_cancelled_during_the_download_does_not_stop_the_install()
    {
        var rig = await RigAsync();
        using var request = new CancellationTokenSource();
        onDownload = async token =>
        {
            await request.CancelAsync();
            token.ThrowIfCancellationRequested();
        };

        await InstallAsync(rig, "1.0.0", request.Token);

        (await StateAsync(rig)).Should().Be(new Installed("1.0.0", "1.0.0", "1.0.0"));
        (await OperationsAsync(rig)).Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.Done);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_operation_closed_while_the_install_runs_leaves_everything_unchanged(bool duringDownload)
    {
        var rig = await RigAsync();
        await InstallAsync(rig, "1.0.0");
        async Task CloseAsync(CancellationToken token)
        {
            var open = (await rig.Operations.OpenAsync(token)).Single();
            await rig.Operations.FailAsync(open.Id, "interrupted", "The server restarted.", token);
        }

        if (duringDownload)
            onDownload = CloseAsync;
        else
            pool.Answer = CloseAsync;

        var update = () => InstallAsync(rig, "2.0.0");

        await update.Should().ThrowAsync<PluginOperationEndedException>();
        (await StateAsync(rig)).Should().Be(new Installed("1.0.0", "1.0.0", "1.0.0"));
        (await OperationsAsync(rig)).Last().ReasonCode.Should().Be("interrupted", "the reason that closed it stays");
    }

    [Fact]
    public async Task An_install_that_outlives_its_deadline_is_stopped_and_closes_its_operation()
    {
        var rig = await RigAsync();
        onDownload = async token =>
        {
            time.Advance(PluginReleaseInstaller.Deadline);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };

        var install = () => InstallAsync(rig, "1.0.0");

        (await install.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallTimedOutReason);
        (await StateAsync(rig)).Should().Be(new Installed(null, null, null));
        (await OperationsAsync(rig)).Should().ContainSingle()
            .Which.ReasonCode.Should().Be(PluginInstallFailedException.InstallTimedOutReason);
    }

    private sealed record Installed(string? Granted, string? Recorded, string? Setting);

    private sealed record Rig(string Database, Guid InstanceId, PluginOperations Operations);

    private async Task<Rig> RigAsync()
    {
        var database = "install_operation_" + Guid.NewGuid().ToString("N");
        var db = await TestDbContextFactory.CreateAsync(database);
        disposables.Add(db);
        TestPoolRows.AddDefault(db);
        SeedRelease(db, "1.0.0", createRepository: true);
        SeedRelease(db, "2.0.0", createRepository: false);
        var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .BuildServiceProvider();
        disposables.Add(services);
        return new Rig(database, await SeedInstanceAsync(db), new PluginOperations(
            services.GetRequiredService<IServiceScopeFactory>(), new FakeBackendReplicas("replica-a"), time));
    }

    private async Task InstallAsync(Rig rig, string version, CancellationToken cancellationToken = default)
    {
        time.Advance(TimeSpan.FromSeconds(1));
        await using var db = TestDbContextFactory.Create(rig.Database, ensureFresh: false);
        await Service(db, rig.Operations).InstallAsync(
            actorId, repoId,
            new InstallPluginFromRepositoryRequest(
                version, "Racer", IsEnabled: false,
                Config: new Dictionary<string, string> { ["seed"] = version },
                AcknowledgedAnomalies: ["unsigned_install"],
                InstanceId: rig.InstanceId),
            cancellationToken: cancellationToken);
    }

    private async Task<Installed> StateAsync(Rig rig)
    {
        await using var db = TestDbContextFactory.Create(rig.Database, ensureFresh: false);
        var settings = await Settings(db).GetRawInstanceConfigAsync(rig.InstanceId, TestContext.Current.CancellationToken);
        return new Installed(
            (await db.PluginGrants.AsNoTracking().SingleOrDefaultAsync())?.InstalledVersion,
            (await db.PluginInstallations.AsNoTracking().SingleOrDefaultAsync())?.InstalledVersion,
            settings.GetValueOrDefault("seed"));
    }

    private static async Task<List<PluginOperation>> OperationsAsync(Rig rig)
    {
        await using var db = TestDbContextFactory.Create(rig.Database, ensureFresh: false);
        return await db.PluginOperations.AsNoTracking().OrderBy(operation => operation.StartedUtc).ToListAsync();
    }

    private static IntegrationSettingsStore Settings(ReeveDbContext db) => IntegrationSettingsStoreTestFactory.Create(
        db, DataProtection, NullLogger<IntegrationSettingsStore>.Instance);

    private sealed class ScriptedPool : IPooledTypeVerification
    {
        public Func<CancellationToken, Task> Answer { get; set; } = _ => Task.CompletedTask;

        public List<string> Steps { get; } = [];

        public event Action<PooledTypeRefusal>? Refused
        {
            add { }
            remove { }
        }

        public Task EnsureAsync(string poolId, PooledTypeSource source, CancellationToken cancellationToken)
        {
            Steps.Add($"ensure {poolId} {source.Version}");
            return Answer(cancellationToken);
        }

        public void Forget(string pluginTypeId) => Steps.Add("forget");
    }

    private static async Task<Guid> SeedInstanceAsync(ReeveDbContext db)
    {
        var instance = new PluginInstance(Guid.NewGuid(), PluginTypeId, "Racer", false, DateTimeOffset.UtcNow);
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private void SeedRelease(ReeveDbContext db, string version, bool createRepository)
    {
        var major = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        var framework = $"net{major}.0";
        var dll = Assembly("Racer" + version.Replace('.', '_'), major);
        var dllHash = Hex(dll);
        var manifest = $$"""
        {"pluginTypeId":"{{PluginTypeId}}","version":"{{version}}","displayName":"Racer","dllAssetName":"{{Entry}}","declared":{{Reeve.Tests.Shared.PluginFixtureEntry.DeclaredSection}},"builds":[{"targetFramework":"{{framework}}","sha256":"{{dllHash}}","minSdkVersion":"1.4.0"}]}
        """;
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{framework}/{Entry}") { DataStream = new MemoryStream(dll) });
        var layer = output.ToArray();
        var digest = Hex(layer);
        layers[digest] = layer;
        if (createRepository)
            db.PluginRepositories.Add(new PluginRepository(
                repoId, $"{OciHost}/racer", "Racer", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, manifest, $"{OciHost}/racer:{version}", digest, false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private PluginRepositoryService Service(ReeveDbContext db, IPluginOperations operations)
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var oci = Substitute.For<IOciArtifactClient>();
        oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await onDownload(call.ArgAt<CancellationToken>(4));
                return layers.Single(pair => call.ArgAt<string>(1).Contains(pair.Key, StringComparison.OrdinalIgnoreCase)).Value;
            });
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            CustomPluginsDirectory = Path.Combine(root, Guid.NewGuid().ToString("N")),
        });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var settingsStore = Settings(db);
        var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null));

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            settingsStore,
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(time),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            nativeRegistrar,
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: new EfInstanceConfigWriteCoordinator(db),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            operations: operations,
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Over(pool),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: Substitute.For<ITrustedKeysRevalidationSignal>(),
            indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            timeProvider: time);
    }

    private static byte[] Assembly(string name, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class FixedClock(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
