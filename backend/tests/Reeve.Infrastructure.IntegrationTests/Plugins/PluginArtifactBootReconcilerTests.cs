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

    [Theory]
    [InlineData(false, "signature_required")]
    [InlineData(true, "signature_key_not_configured")]
    public async Task A_boot_restore_reads_the_trusted_keys_from_the_table_with_no_generation(bool revokedBeforeBoot, string reason)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await db.TrustedSigningKeys.Where(k => k.Id == SeedIds.OfficialPublisherTrustedKeyId).ExecuteDeleteAsync();
        var repositoryId = Guid.NewGuid();
        var module = WasmModule();
        var layerBlob = TarWith("plugin.wasm", module);
        var layerDigest = Sha256Hex(layerBlob);
        var manifestJson = $$"""
            {"pluginTypeId":"zigbee2mqtt","version":"1.1.0","displayName":"Zigbee2MQTT","loader":"wasm","moduleAssetName":"plugin.wasm","abiVersion":"1.0.0","sha256":"{{Sha256Hex(module)}}"}
            """;
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "registry.example/reeve-common-plugins/zigbee2mqtt", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        var installation = new PluginInstallation(repositoryId, "zigbee2mqtt", "1.1.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(layerDigest, manifestJson);
        db.PluginInstallations.Add(installation);
        var key = new TrustedSigningKey(
            Guid.NewGuid(), "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=", "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch, null);
        if (revokedBeforeBoot) key.Revoke(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddHours(1));
        db.TrustedSigningKeys.Add(key);
        await db.SaveChangesAsync();
        var store = new TestPluginArtifactStore();
        await store.PutAsync(layerDigest, layerBlob);
        var scopes = new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var root = Path.Combine(Path.GetTempPath(), "reeve-boot-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = RePullBackedBy(
                db, new DatabaseTrustedKeysSource(scopes), store,
                new PluginsOptions { CustomPluginsDirectory = root, RequireSignatureWasm = true });

            var act = async () => await service.EnsureArtifactPresentAsync(repositoryId, "1.1.0", CancellationToken.None);

            (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be(reason);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static byte[] WasmModule()
    {
        var module = new byte[72];
        module[1] = 0x61; module[2] = 0x73; module[3] = 0x6D; module[4] = 0x01;
        Array.Fill(module, (byte)0x11, 8, module.Length - 8);
        return module;
    }

    private static byte[] TarWith(string entryName, byte[] content)
    {
        using var output = new MemoryStream();
        using (var writer = new System.Formats.Tar.TarWriter(output, leaveOpen: true))
        {
            writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(content, writable: false),
            });
        }
        return output.ToArray();
    }

    private static string Sha256Hex(byte[] content)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();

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
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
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
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                pluginsOptions,
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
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
            store ?? new TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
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
