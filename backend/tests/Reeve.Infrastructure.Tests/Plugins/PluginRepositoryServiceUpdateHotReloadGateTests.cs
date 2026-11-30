using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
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
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceUpdateHotReloadGateTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string NewVersion = "1.1.0";
    private const string OldVersion = "1.0.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IDataProtectionProvider dataProtection = new EphemeralDataProtectionProvider();
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly INativePluginTypeRegistrar nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}"
    }
    """;

    public PluginRepositoryServiceUpdateHotReloadGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-hotreload-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
            });

        instanceManager.ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion));
        instanceManager.StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    private static byte[] BuildTarWithRealAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var realAssemblyPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(realAssemblyPath);
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private void SeedRunningInstanceAwaitingUpdate(bool withInstance = true)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));

        if (withInstance)
            db.PluginInstances.Add(new PluginInstance(
                instanceId, PluginTypeId, "Zigbee2MQTT", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: OldVersion));
        db.SaveChanges();

        instanceManager.IsInstanceRunning(instanceId).Returns(true);
    }

    private readonly Reeve.Infrastructure.Plugins.PluginTypeActivationGate activationGate = new();

    private PluginRepositoryService CreateService(
        Reeve.Application.Bootstrap.ISafeModeState? safeMode = null,
        Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords? runtimeRecords = null,
        PluginRegistry? registry = null,
        IIntegrationSettingsStore? pluginFacingStore = null,
        Reeve.Application.Secrets.ISecretProviderRegistry? secretRegistry = null,
        bool requireReferences = false,
        Microsoft.Extensions.Logging.ILogger<PluginRepositoryService>? logger = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = new IntegrationSettingsStore(db, dataProtection, NullLogger<IntegrationSettingsStore>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            new Reeve.Infrastructure.Tests.Fakes.InMemoryInstanceConfigWriteCoordinator(db),
            new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter());

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            instanceManager,
            pluginFacingStore ?? settingsStore,
            settingsStore,
            settingsStore,
            secretRegistry ?? Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            nativeTypeRegistrar,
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

            logger ?? NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: activationGate,
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            safeModeState: safeMode ?? new Reeve.Application.Bootstrap.SafeModeState(false, null),
            runtimeRecords: runtimeRecords ?? Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            pluginRegistry: registry,
            configWriteCoordinator: new Reeve.Infrastructure.Tests.Fakes.InMemoryInstanceConfigWriteCoordinator(db),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            secretReferenceOptions: SecretReferenceOptions(requireReferences),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private static IOptionsMonitor<Reeve.Infrastructure.Secrets.SecretReferenceOptions> SecretReferenceOptions(bool required)
    {
        var options = Substitute.For<IOptionsMonitor<Reeve.Infrastructure.Secrets.SecretReferenceOptions>>();
        options.CurrentValue.Returns(new Reeve.Infrastructure.Secrets.SecretReferenceOptions { RequireReferences = required });
        return options;
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private InstallPluginFromRepositoryRequest UpdateRequest() =>
        new(NewVersion, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    [Fact]
    public async Task An_install_of_a_type_with_instances_that_names_none_is_refused_and_touches_no_instance()
    {
        SeedRunningInstanceAwaitingUpdate();

        var act = () => CreateService().InstallAsync(actorId, repoId, UpdateRequest() with { InstanceId = null }, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstanceNotNamedReason);
        await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        (await db.PluginInstallations.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_that_names_an_instance_being_deleted_is_refused_and_touches_nothing()
    {
        SeedRunningInstanceAwaitingUpdate();
        var row = await db.PluginInstances.SingleAsync();
        db.Entry(row).Property(entity => entity.IsEnabled).CurrentValue = false;
        db.Entry(row).Property(entity => entity.DeletingSinceUtc).CurrentValue = DateTimeOffset.UnixEpoch;
        await db.SaveChangesAsync();

        var act = () => CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        (await act.Should().ThrowAsync<Reeve.Application.Plugins.PluginInstanceDeletingException>())
            .Which.InstanceId.Should().Be(instanceId);
        await instanceManager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        (await db.PluginInstallations.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_install_of_a_type_without_instances_needs_no_instance_and_records_the_installation()
    {
        SeedRunningInstanceAwaitingUpdate(withInstance: false);

        await CreateService().InstallAsync(actorId, repoId, UpdateRequest() with { InstanceId = null }, CancellationToken.None);

        (await db.PluginInstallations.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(NewVersion);
    }

    [Fact]
    public async Task Updating_a_running_instance_hot_reloads_it_even_when_the_request_says_IsEnabled_false()
    {
        SeedRunningInstanceAwaitingUpdate();

        await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    private async Task<(string Stored, IReadOnlyDictionary<string, string> Read)> InstallWithConfigAsync(
        PluginRegistry? registry, string? recordedSensitiveNames, Dictionary<string, string> config,
        IIntegrationSettingsStore? pluginFacingStore = null)
    {
        SeedRunningInstanceAwaitingUpdate();
        if (recordedSensitiveNames is not null)
        {
            var instance = await db.PluginInstances.FirstAsync(p => p.Id == instanceId);
            instance.SetSensitiveFieldNamesJson(recordedSensitiveNames, DateTimeOffset.UnixEpoch);
            await db.SaveChangesAsync();
        }

        var service = CreateService(registry: registry, pluginFacingStore: pluginFacingStore);
        await service.InstallAsync(
            actorId, repoId,
            new InstallPluginFromRepositoryRequest(
                NewVersion, "Zigbee2MQTT", Config: config, AcknowledgedAnomalies: new[] { "unsigned_install" },
                InstanceId: instanceId),
            CancellationToken.None);

        var key = instanceId.ToString("N");
        var stored = (await db.IntegrationSettings.AsNoTracking().SingleAsync(s => s.IntegrationKey == key && s.SettingKey == "settings")).ValueJson;
        var store = new IntegrationSettingsStore(db, dataProtection, NullLogger<IntegrationSettingsStore>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            new Reeve.Infrastructure.Tests.Fakes.InMemoryInstanceConfigWriteCoordinator(db),
            new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter());
        return (stored, await store.GetInstanceConfigAsync(instanceId));
    }

    [Fact]
    public async Task Operator_config_saved_on_an_update_encrypts_the_fields_the_instance_recorded_as_sensitive()
    {
        var (stored, _) = await InstallWithConfigAsync(
            registry: null, recordedSensitiveNames: "[\"apiKey\"]",
            new Dictionary<string, string> { ["apiKey"] = "flow-secret-value", ["host"] = "broker.local" });

        stored.Should().NotContain("flow-secret-value", "a config-flow secret is recorded only on the instance");
        stored.Should().Contain("broker.local");
    }

    [Fact]
    public async Task Operator_config_saved_on_an_update_does_not_read_through_the_provider_backed_store()
    {
        var pluginFacing = Substitute.For<IIntegrationSettingsStore>();
        pluginFacing.GetInstanceConfigAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyDictionary<string, string>>>(_ => throw new Reeve.Application.Secrets.SecretProviderException(
                Reeve.Application.Secrets.SecretProviderFailureKind.Unavailable, "provider outage"));

        var (stored, _) = await InstallWithConfigAsync(
            registry: null, recordedSensitiveNames: "[\"apiKey\"]",
            new Dictionary<string, string> { ["apiKey"] = "flow-secret-value", ["host"] = "broker.local" },
            pluginFacing);

        stored.Should().Contain("broker.local");
        await pluginFacing.DidNotReceiveWithAnyArgs().GetInstanceConfigAsync(default, default);
    }

    [Fact]
    public async Task Operator_config_saved_on_an_update_encrypts_the_fields_the_type_schema_declares_sensitive()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(PluginTypeId);
        factory.ConfigurationSchema.Returns(new[]
        {
            new PluginConfigField("password", "Password", PluginConfigFieldType.Password, false, Sensitive: false, null, null),
        });
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PluginTypeId] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        var (stored, read) = await InstallWithConfigAsync(
            registry, recordedSensitiveNames: null,
            new Dictionary<string, string> { ["password"] = "schema-secret-value", ["host"] = "broker.local" });

        stored.Should().NotContain("schema-secret-value");
        read["password"].Should().Be("schema-secret-value", "the store decrypts it again on read");
    }

    [Fact]
    public async Task Repository_update_cannot_persist_a_typed_secret_when_references_are_required()
    {
        SeedRunningInstanceAwaitingUpdate();
        var instance = await db.PluginInstances.FirstAsync(p => p.Id == instanceId);
        instance.SetSensitiveFieldNamesJson("[\"apiKey\"]", DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();
        var service = CreateService(secretRegistry: VaultRegistry(), requireReferences: true);

        var act = () => service.InstallAsync(actorId, repoId,
            new InstallPluginFromRepositoryRequest(NewVersion, "Zigbee2MQTT",
                Config: new Dictionary<string, string> { ["apiKey"] = "typed-secret" },
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*requires*secret reference*");
        (await StoredSettingsAsync()).Should().BeNull();
    }

    private const string Reference = "ref:vault:app/key#value";

    private static Reeve.Application.Secrets.ISecretProviderRegistry VaultRegistry()
    {
        var provider = Substitute.For<Reeve.Application.Secrets.ISecretProvider>();
        provider.Id.Returns("vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        return new Reeve.Infrastructure.Secrets.SecretProviderRegistry([provider]);
    }

    private async Task<Func<Task>> UpdateSecretConfigAsync(Dictionary<string, string> config,
        Dictionary<string, string>? storedRaw = null)
    {
        SeedRunningInstanceAwaitingUpdate();
        var instance = await db.PluginInstances.FirstAsync(p => p.Id == instanceId);
        instance.SetSensitiveFieldNamesJson("[\"apiKey\"]", DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();
        if (storedRaw is not null)
        {
            var writer = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, dataProtection,
                NullLogger<IntegrationSettingsStore>.Instance);
            await writer.SaveRawInstanceConfigAsync(instanceId, storedRaw, ["apiKey"], DateTimeOffset.UnixEpoch);
        }
        var service = CreateService(secretRegistry: VaultRegistry());
        return () => service.InstallAsync(actorId, repoId,
            new InstallPluginFromRepositoryRequest(NewVersion, "Zigbee2MQTT", Config: config,
                AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId),
            CancellationToken.None);
    }

    private async Task<string?> StoredSettingsAsync()
    {
        var key = instanceId.ToString("N");
        return (await db.IntegrationSettings.AsNoTracking()
            .SingleOrDefaultAsync(s => s.IntegrationKey == key && s.SettingKey == "settings"))?.ValueJson;
    }

    [Fact]
    public async Task An_update_that_binds_a_reference_without_secrets_bind_is_refused_and_saves_nothing()
    {
        authz.EnsurePermissionAsync(actorId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PermissionDeniedException(PermissionCodes.SecretsBind)));
        var update = await UpdateSecretConfigAsync(new Dictionary<string, string> { ["apiKey"] = Reference, ["host"] = "broker.local" });

        await update.Should().ThrowAsync<PermissionDeniedException>();

        (await StoredSettingsAsync()).Should().BeNull("the refused update writes no config");
        await audit.DidNotReceive().WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "secrets.bind"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_that_binds_a_reference_with_secrets_bind_stores_the_reference_and_audits_the_bind()
    {
        var update = await UpdateSecretConfigAsync(new Dictionary<string, string> { ["apiKey"] = Reference });

        await update();

        (await StoredSettingsAsync()).Should().Contain(Reference, "a reference is stored as written, never resolved");
        await authz.Received().EnsurePermissionAsync(actorId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "secrets.bind"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("host", Reference, Reeve.Application.Secrets.SecretProviderFailureKind.InvalidReference)]
    [InlineData("apiKey", "ref:vault:other/key#value", Reeve.Application.Secrets.SecretProviderFailureKind.Forbidden)]
    public async Task An_update_with_a_reference_outside_a_secret_field_or_the_provider_allowlist_is_refused(
        string field, string reference, Reeve.Application.Secrets.SecretProviderFailureKind expected)
    {
        var update = await UpdateSecretConfigAsync(new Dictionary<string, string> { [field] = reference });

        (await update.Should().ThrowAsync<Reeve.Infrastructure.Secrets.SecretReferenceRefusedException>())
            .Which.Kind.Should().Be(expected);
        (await StoredSettingsAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_masked_update_keeps_the_stored_reference_and_audits_no_unbind()
    {
        var update = await UpdateSecretConfigAsync(
            new Dictionary<string, string> { ["apiKey"] = "***", ["host"] = "broker.local" },
            storedRaw: new Dictionary<string, string> { ["apiKey"] = Reference });

        await update();

        (await StoredSettingsAsync()).Should().Contain(Reference);
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "secrets.unbind" || entry.Action == "secrets.bind"), Arg.Any<CancellationToken>());
        await authz.DidNotReceive().EnsurePermissionAsync(actorId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Installing_onto_a_DISABLED_instance_does_not_reload()
    {
        SeedRunningInstanceAwaitingUpdate();
        var instance = await db.PluginInstances.FirstAsync(p => p.Id == instanceId);
        instance.SetEnabled(false, DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();
        instanceManager.IsInstanceRunning(instanceId).Returns(false);

        await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await instanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

    }

    [Fact]
    public async Task An_install_registers_nothing_while_an_activation_of_its_type_holds_the_gate()
    {
        SeedRunningInstanceAwaitingUpdate();
        var inFlight = await activationGate.EnterAsync(PluginTypeId, CancellationToken.None);

        var install = CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);
        await Spin.UntilAsync(() => activationGate.EntrantsFor(PluginTypeId) == 2 || install.IsCompleted);

        install.IsCompleted.Should().BeFalse("the install queues behind the activation in flight");
        _ = nativeTypeRegistrar.DidNotReceive().RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        inFlight.Dispose();
        await install;
        _ = nativeTypeRegistrar.Received(1).RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Installing_a_native_plugin_hot_registers_its_TYPE_into_the_live_registry()
    {
        SeedRunningInstanceAwaitingUpdate();

        await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        _ = nativeTypeRegistrar.Received(1).RegisterFromDirectoryAsync(
            Arg.Is<string>(dir => dir.Contains(NewVersion, StringComparison.Ordinal)), NewVersion, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_DISABLED_install_still_hot_registers_the_TYPE()
    {
        SeedRunningInstanceAwaitingUpdate();
        var instance = await db.PluginInstances.FirstAsync(p => p.Id == instanceId);
        instance.SetEnabled(false, DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();
        instanceManager.IsInstanceRunning(instanceId).Returns(false);

        await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        _ = nativeTypeRegistrar.Received(1).RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await instanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_declined_type_registration_does_not_fail_the_install()
    {
        SeedRunningInstanceAwaitingUpdate();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, PluginTypeId, "entry_dll_missing")
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("entry_dll_missing", NewVersion),
            });

        var act = async () => await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        await instanceManager.Received(1).ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_declined_type_registration_on_a_fresh_install_with_no_instance_is_still_reported()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, PluginTypeId, "reserved_plugin_type_id")
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("reserved_plugin_type_id", null)
                    { RepeatsOnBoot = true },
            });

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest() with { InstanceId = null }, CancellationToken.None);

        response.ArtifactRejectedReason.Should().Be("reserved_plugin_type_id",
            "a repeats-on-boot registration refusal must be reported even with no instance to badge");
        response.RequiresRestart.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_type_registration_makes_a_reloaded_install_require_a_restart(bool registrationThrows)
    {
        SeedRunningInstanceAwaitingUpdate();
        instanceManager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion));
        if (registrationThrows)
        {
            nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Throws(new InvalidOperationException("registry torn"));
        }
        else
        {
            nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(new NativeRegisterOutcome(false, PluginTypeId, "factory threw")
                {
                    Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("factory threw", NewVersion),
                });
        }

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
        instanceManager.Received(1).MarkRequiresRestart(instanceId, Arg.Any<string>());
    }

    [Fact]
    public async Task In_safe_mode_an_install_reloads_nothing_and_needs_no_restart()
    {
        SeedRunningInstanceAwaitingUpdate();
        var safeMode = Substitute.For<Reeve.Application.Bootstrap.ISafeModeState>();
        safeMode.IsActive.Returns(true);

        var response = await CreateService(safeMode).InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await instanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await instanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        response.RequiresRestart.Should().BeFalse();
        instanceManager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task A_registered_type_and_a_reload_at_the_new_version_need_no_restart()
    {
        SeedRunningInstanceAwaitingUpdate();
        instanceManager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion));
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
            });

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeFalse();
        instanceManager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task A_native_update_whose_boot_only_parts_are_pending_requires_a_restart()
    {
        SeedRunningInstanceAwaitingUpdate();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
                BootOnlyPartsPending = true,
            });

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
        instanceManager.Received(1).MarkRequiresRestart(
            instanceId, Reeve.Infrastructure.Plugins.Runtime.ActivationRemedyFunction.BootOnlyPartsReason(NewVersion));
    }

    [Fact]
    public async Task A_native_update_names_the_pending_kinds_in_its_badge()
    {
        SeedRunningInstanceAwaitingUpdate();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
                BootOnlyPartsPending = true,
                PendingBootOnlyPartKinds = Reeve.Infrastructure.Plugins.Runtime.BootOnlyPartKinds.Triggers,
            });

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
        instanceManager.Received(1).MarkRequiresRestart(
            instanceId,
            Reeve.Infrastructure.Plugins.Runtime.ActivationRemedyFunction.BootOnlyPartsReason(
                NewVersion, Reeve.Infrastructure.Plugins.Runtime.BootOnlyPartKinds.Triggers));
    }

    [Fact]
    public async Task A_native_update_without_pending_boot_only_parts_needs_no_restart()
    {
        SeedRunningInstanceAwaitingUpdate();

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeFalse();
        instanceManager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task A_failed_fresh_start_asks_for_a_restart()
    {
        SeedRunningInstanceAwaitingUpdate();
        instanceManager.IsInstanceRunning(instanceId).Returns(false);
        instanceManager.StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("port in use", NewVersion));

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_reload_asks_for_a_restart()
    {
        SeedRunningInstanceAwaitingUpdate();
        instanceManager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("the assembly file is locked", NewVersion));

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
    }

    [Fact]
    public async Task A_stopping_replica_in_safe_mode_does_not_report_the_install_as_active()
    {
        SeedRunningInstanceAwaitingUpdate();
        var safeMode = Substitute.For<Reeve.Application.Bootstrap.ISafeModeState>();
        safeMode.IsActive.Returns(true);
        var lifetime = Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(new CancellationToken(canceled: true));
        var records = new Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords(
            new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger(), safeMode,
            Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>(),
            new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>()), Substitute.For<ISystemClock>(), lifetime);
        records.IsStopping.Should().BeTrue();

        var response = await CreateService(safeMode, records).InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeTrue();
    }

    private const string DoorBlock = "zigbee2mqtt.block";

    [Fact]
    public async Task An_update_with_equal_blocks_swaps_them_after_the_reload_and_needs_no_restart_for_them()
    {
        SeedRunningInstanceAwaitingUpdate();
        var incoming = TestBlockFactory.Int(DoorBlock, "Count");
        var (blocks, booted) = PrepareBlockSwap(instanceless: false, incoming);
        ReeveWorkflow.Abstractions.IWorkflowBlockFactory? atReload = null;
        instanceManager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                atReload = blocks.Find(DoorBlock);
                return new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion);
            });

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        atReload.Should().BeSameAs(booted, "the blocks are written after the reload");
        blocks.Find(DoorBlock).Should().BeSameAs(incoming);
        response.RequiresRestart.Should().BeFalse();
        instanceManager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task An_update_whose_blocks_changed_shape_keeps_them_and_names_the_block_on_the_restart_badge()
    {
        SeedRunningInstanceAwaitingUpdate();
        var (blocks, booted) = PrepareBlockSwap(instanceless: false, TestBlockFactory.String(DoorBlock, "Count"));

        var response = await CreateService().InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        blocks.Find(DoorBlock).Should().BeSameAs(booted);
        response.RequiresRestart.Should().BeTrue();
        instanceManager.Received(1).MarkRequiresRestart(instanceId, Arg.Is<string>(reason => reason.Contains(DoorBlock)));
    }

    [Fact]
    public async Task A_plugin_without_instances_installs_its_blocks_live_on_the_serving_replica()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var incoming = TestBlockFactory.Int(DoorBlock, "Count");
        var (blocks, _) = PrepareBlockSwap(instanceless: true, incoming);
        var log = new RecordingLogger<PluginRepositoryService>();

        var response = await CreateService(logger: log).InstallAsync(actorId, repoId, UpdateRequest() with { InstanceId = null }, CancellationToken.None);

        blocks.Find(DoorBlock).Should().BeSameAs(incoming);
        response.RequiresRestart.Should().BeFalse();
        response.ArtifactRejectedReason.Should().BeNull();
        log.Entries.Should().NotContain(entry => entry.Message.Contains("was not hot-registered"));
    }

    private (Reeve.Infrastructure.Automations.WorkflowBlockRegistry Blocks, ReeveWorkflow.Abstractions.IWorkflowBlockFactory Booted)
        PrepareBlockSwap(bool instanceless, ReeveWorkflow.Abstractions.IWorkflowBlockFactory incoming)
    {
        var blocks = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []);
        var booted = TestBlockFactory.Int(DoorBlock, "Count");
        blocks.ReplaceOwnedBlocks(PluginTypeId, [booted]);
        var ledger = new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger();
        ledger.RecordBootOnlyParts(PluginTypeId, Reeve.Infrastructure.Plugins.Runtime.BootOnlyPartKinds.WorkflowBlocks, OldVersion);
        var swap = new NativeBlockSwap(
            PluginTypeId, NewVersion, [incoming], Reeve.Infrastructure.Plugins.Runtime.BootOnlyPartKinds.WorkflowBlocks, blocks, ledger,
            Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), NullLogger.Instance);
        var verdict = swap.Verdict();
        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(instanceless
                ? new NativeRegisterOutcome(false, PluginTypeId, "no_plugin_factory") { Instanceless = true, Blocks = swap }
                : new NativeRegisterOutcome(true, PluginTypeId, null)
                {
                    Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
                    BootOnlyPartsPending = verdict.Pending,
                    PendingBootOnlyPartKinds = verdict.NamedKinds,
                    Blocks = swap,
                });
        return (blocks, booted);
    }
}
