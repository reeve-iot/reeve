using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginEntrySignatureRevalidationTests
{
    [Fact]
    public async Task Sweep_updates_resolved_flat_entry_and_leaves_newer_runtime_refusal_untouched()
    {
        var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "reeve-revalidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtimeMajor = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        try
        {
            db.PluginRepositories.Add(new PluginRepository(repositoryId, $"registry.example/revalidate-{repositoryId:N}",
                "Revalidate", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
            AddInstall(db, repositoryId, root, "accepted", "1.0.0", "Accepted.dll", null);
            AddInstall(db, repositoryId, root, "future", "2.0.0", "Future.dll",
                $".NETCoreApp,Version=v{runtimeMajor + 1}.0");
            await db.SaveChangesAsync();

            var service = CreateService(db, root, runtimeMajor);

            var changed = await service.RevalidateInstalledSignaturesAsync(
                await db.PluginRepositories.SingleAsync(), CancellationToken.None, TrustedKeysConfig.Empty);

            changed.Should().Be(1);
            db.ChangeTracker.Clear();
            var statuses = await db.PluginInstallations.AsNoTracking().ToDictionaryAsync(row => row.PluginTypeId, row => row.SignatureStatus);
            statuses["accepted"].Should().Be(SignatureStatus.Unsigned);
            statuses["future"].Should().Be(SignatureStatus.Verified);
        }
        finally
        {
            await db.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Sweep_records_failed_for_a_list_layer_whose_build_was_replaced_after_install_and_verified_for_an_intact_one()
    {
        var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "reeve-revalidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runtimeMajor = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
        using var key = NSec.Cryptography.Key.Import(NSec.Cryptography.SignatureAlgorithm.Ed25519,
            Enumerable.Repeat((byte)5, 32).ToArray(), NSec.Cryptography.KeyBlobFormat.RawPrivateKey);
        var publicKey = Convert.ToBase64String(key.PublicKey.Export(NSec.Cryptography.KeyBlobFormat.RawPublicKey));
        try
        {
            var repo = new PluginRepository(repositoryId, $"registry.example/revalidate-{repositoryId:N}",
                "Revalidate", null, true, PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
            repo.SetSigningKey(publicKey, null);
            db.PluginRepositories.Add(repo);
            AddListInstall(db, repositoryId, root, "intact", "1.0.0", runtimeMajor, key, tamper: false);
            AddListInstall(db, repositoryId, root, "tampered", "2.0.0", runtimeMajor, key, tamper: true);
            await db.SaveChangesAsync();

            var service = CreateService(db, root, runtimeMajor);

            await service.RevalidateInstalledSignaturesAsync(await db.PluginRepositories.SingleAsync(), CancellationToken.None, TrustedKeysConfig.Empty);

            db.ChangeTracker.Clear();
            var statuses = await db.PluginInstallations.AsNoTracking().ToDictionaryAsync(row => row.PluginTypeId, row => row.SignatureStatus);
            statuses["intact"].Should().Be(SignatureStatus.Verified);
            statuses["tampered"].Should().Be(SignatureStatus.VerificationFailed);
        }
        finally
        {
            await db.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] ManagedAssembly(string name, int major)
    {
        var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName(name), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new System.Reflection.Emit.CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    private static void AddListInstall(
        ReeveDbContext db, Guid repositoryId, string root, string typeId, string version, int runtimeMajor,
        NSec.Cryptography.Key key, bool tamper)
    {
        var installDir = Path.Combine(root, repositoryId.ToString("D"), version);
        var builds = new List<string>();
        foreach (var major in new[] { runtimeMajor - 1, runtimeMajor })
        {
            var bytes = ManagedAssembly(typeId, major);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            var signature = Convert.ToBase64String(NSec.Cryptography.SignatureAlgorithm.Ed25519.Sign(key, System.Text.Encoding.UTF8.GetBytes(hash)));
            builds.Add($"{{\"targetFramework\":\"net{major}.0\",\"sha256\":\"{hash}\",\"signature\":\"{signature}\",\"minBackendVersion\":\"0.0.1\"}}");
            Directory.CreateDirectory(Path.Combine(installDir, $"net{major}.0"));
            File.WriteAllBytes(Path.Combine(installDir, $"net{major}.0", "Plugin.dll"),
                tamper && major == runtimeMajor ? ManagedAssembly("Replaced", major) : bytes);
        }

        var manifest = $$"""{"pluginTypeId":"{{typeId}}","version":"{{version}}","displayName":"{{typeId}}","loader":"native","dllAssetName":"Plugin.dll","builds":[{{string.Join(",", builds)}}]}""";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, DateTimeOffset.UnixEpoch, manifest,
            $"registry.example/revalidate:{version}", new string('a', 64), false, DateTimeOffset.UnixEpoch));
        var installation = new PluginInstallation(repositoryId, typeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(SignatureStatus.Unknown, null);
        db.PluginInstallations.Add(installation);
    }

    private static void AddInstall(
        ReeveDbContext db, Guid repositoryId, string root, string typeId, string version, string dllName,
        string? targetFramework)
    {
        var installDir = Path.Combine(root, repositoryId.ToString("D"), version);
        Directory.CreateDirectory(installDir);
        if (targetFramework is null)
        {
            File.Copy(typeof(PluginRepositoryService).Assembly.Location, Path.Combine(installDir, dllName));
        }
        else
        {
            var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new System.Reflection.AssemblyName("FuturePlugin"), typeof(object).Assembly);
            var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
            builder.SetCustomAttribute(new System.Reflection.Emit.CustomAttributeBuilder(constructor, [targetFramework]));
            builder.DefineDynamicModule("main");
            using var stream = File.Create(Path.Combine(installDir, dllName));
            builder.Save(stream);
        }

        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(installDir, dllName)))).ToLowerInvariant();
        var manifest = $$"""{"pluginTypeId":"{{typeId}}","version":"{{version}}","displayName":"{{typeId}}","sha256":"{{sha256}}","loader":"native","dllAssetName":"{{dllName}}"}""";
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, DateTimeOffset.UnixEpoch, manifest,
            $"registry.example/revalidate:{version}", new string('a', 64), false, DateTimeOffset.UnixEpoch));
        var installation = new PluginInstallation(repositoryId, typeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.SetSignature(SignatureStatus.Verified, "prior-key");
        db.PluginInstallations.Add(installation);
    }

    private static PluginRepositoryService CreateService(ReeveDbContext db, string pluginsRoot, int runtimeMajor)
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var hostRuntime = new Reeve.Application.Versioning.HostRuntimeVersion(runtimeMajor);
        var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            IntegrationSettingsStoreTestFactory.Create(
                db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IInstanceConfigReader>(),
            Substitute.For<IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            Substitute.For<ISystemClock>(),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<IOciArtifactClient>(),
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            nativeRegistrar,
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                pluginsOptions,
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: hostRuntime, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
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
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
            rollFleet: Substitute.For<IPluginRollFleetGate>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            hostRuntime: hostRuntime,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }
}
