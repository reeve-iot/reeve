using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Cluster.Mutex;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Plugins.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginArtifactBootReconcilerTests
{
    [Fact]
    public async Task A_record_whose_repository_is_gone_is_reported_as_permanent_not_transient()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deletedRepositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            deletedRepositoryId, "orphaned-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var logger = new RecordingLogger();

        var coordinates = await PluginArtifactBootReconciler.ReadInstalledCoordinatesAsync(db, CancellationToken.None);
        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            RePullBackedBy(db), coordinates, logger, CancellationToken.None);

        restored.Should().Be(0);
        coordinates.Should().ContainSingle()
            .Which.Should().Be(new PluginArtifactCoordinate(deletedRepositoryId, "orphaned-plugin", "1.4.2"));
        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain(deletedRepositoryId.ToString()).And.Contain("repository_not_found")
            .And.Contain("orphaned-plugin")
            .And.Contain("does NOT recover on its own");
        logger.AllText.Should().NotContain("until its source is reachable",
            "the repository is gone for good — nothing an operator waits for will bring it back");
    }

    [Fact]
    public async Task A_record_whose_release_is_gone_is_reported_as_permanent_not_transient()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "registry.example/reeve/reeve-plugin-matter", "Matter", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "matter", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var logger = new RecordingLogger();

        var coordinates = await PluginArtifactBootReconciler.ReadInstalledCoordinatesAsync(db, CancellationToken.None);
        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            RePullBackedBy(db), coordinates, logger, CancellationToken.None);

        restored.Should().Be(0);
        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain("1.4.2").And.Contain("release_not_found").And.Contain("does NOT recover on its own");
        logger.AllText.Should().NotContain("until its source is reachable");
    }

    [Fact]
    public async Task An_installed_type_with_no_instances_and_no_grant_is_still_re_pulled()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "my-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var coordinates = await PluginArtifactBootReconciler.ReadInstalledCoordinatesAsync(db, CancellationToken.None);

        coordinates.Should().ContainSingle()
            .Which.Should().Be(new PluginArtifactCoordinate(repositoryId, "my-plugin", "1.4.2"));
    }

    [Fact]
    public async Task A_grant_is_not_a_source_of_coordinates_even_when_it_carries_a_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var installedRepo = Guid.NewGuid();
        var grantOnlyRepo = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            installedRepo, "installed-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            grantOnlyRepo, "grant-only", [], [], [], DateTimeOffset.UnixEpoch, installedVersion: "9.9.9"));
        await db.SaveChangesAsync();

        var coordinates = await PluginArtifactBootReconciler.ReadInstalledCoordinatesAsync(db, CancellationToken.None);

        coordinates.Should().ContainSingle()
            .Which.Should().Be(new PluginArtifactCoordinate(installedRepo, "installed-plugin", "1.4.2"));
    }

    private static IPluginArtifactRePull RePullBackedBy(
        ReeveDbContext db, ITrustedKeysSource? trustedKeys = null, IPluginArtifactStore? store = null, PluginsOptions? options = null)
    {
        var pluginsOptions = Options.Create(options ?? new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, trustedKeys ?? new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new TestClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<IOciArtifactClient>(),
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            store ?? new TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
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
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _entries = new();

        public string AllText
        {
            get { lock (_entries) return string.Join("\n", _entries.Select(e => e.Text)); }
        }

        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception) + " " + exception));
        }
    }
}
