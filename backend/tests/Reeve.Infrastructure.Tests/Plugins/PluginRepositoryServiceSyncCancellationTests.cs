using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceSyncCancellationTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Slug = $"{OciHost}/reeve/reeve-plugin-matter";

    private static readonly DateTimeOffset PreviousSync = new(2026, 7, 21, 17, 45, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 7, 21, 19, 7, 4, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceSyncCancellationTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var repo = new PluginRepository(
            repoId, Slug, "Matter", null, true, PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        repo.MarkSyncSuccess(PreviousSync);
        db.PluginRepositories.Add(repo);
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private static byte[] ConfigBlobFor(string version) => Encoding.UTF8.GetBytes($$"""
    {
      "pluginTypeId": "matter",
      "version": "{{version}}",
      "displayName": "Matter",
      "dllAssetName": "Matter.dll",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1"
    }
    """);

    private static OciPluginDescriptor DescriptorFor(string version) =>
        new(ConfigBlobFor(version), "application/json",
            "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            "application/vnd.reeve.plugin.layer.v1.tar",
            "sha256:2222222222222222222222222222222222222222222222222222222222222222");

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    [Fact]
    public async Task A_sync_cancelled_mid_walk_records_the_failure_instead_of_looking_like_a_no_op()
    {
        using var cts = new CancellationTokenSource();
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { "2.11.8", "2.11.7" });
        ociClient.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<OciPluginDescriptor>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var act = () => CreateService().SyncInternalAsync(repoId, actorId, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the caller must still see the cancellation");

        var repo = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId);
        repo.LastSyncError.Should().NotBeNullOrWhiteSpace(
            "a cancelled sync that silently leaves LastSyncError NULL is what made this bug undiagnosable");
        repo.LastSyncedAtUtc.Should().Be(Now,
            "the attempt happened, so its timestamp must move — a stale timestamp reads as 'never ran'");
    }

    [Fact]
    public async Task Releases_indexed_before_the_cancellation_are_kept_rather_than_discarded()
    {
        using var cts = new CancellationTokenSource();
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { "2.11.8", "2.11.7" });
        ociClient.GetPluginDescriptorAsync($"{Slug}:2.11.8", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(DescriptorFor("2.11.8"));
        ociClient.GetPluginDescriptorAsync($"{Slug}:2.11.7", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<OciPluginDescriptor>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var act = () => CreateService().SyncInternalAsync(repoId, actorId, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        var versions = await db.PluginRepositoryReleases.AsNoTracking()
            .Where(r => r.RepositoryId == repoId).Select(r => r.Version).ToListAsync();
        versions.Should().Contain("2.11.8",
            "a release whose manifest was fetched successfully must be committed even when a later tag cancels");
    }

    [Fact]
    public async Task A_successful_sync_still_clears_the_error_and_commits()
    {
        ociClient.ListTagsAsync(Slug, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { "2.11.8" });
        ociClient.GetPluginDescriptorAsync($"{Slug}:2.11.8", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(DescriptorFor("2.11.8"));

        await CreateService().SyncInternalAsync(repoId, actorId, CancellationToken.None);

        var repo = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId);
        repo.LastSyncError.Should().BeNull();
        repo.LastSyncedAtUtc.Should().Be(Now);
        (await db.PluginRepositoryReleases.AsNoTracking().CountAsync(r => r.RepositoryId == repoId)).Should().Be(1);
    }
}
