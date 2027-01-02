using Reeve.Infrastructure.Tests.Plugins;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using System.Formats.Tar;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using Reeve.PluginPackaging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginRepositoryServiceBuildsInstallTests : IDisposable
{
    private const string OciHost = "registry.example";
    private const string Version = "1.0.0";
    private const string Entry = "Reeve.Plugins.Fixture.dll";
    private const string TypeId = "fixture.plugin";

    private readonly string _dbName = "builds_" + Guid.NewGuid().ToString("N");
    private readonly ReeveDbContext _db;
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IOciArtifactClient _oci = Substitute.For<IOciArtifactClient>();
    private readonly Reeve.Plugins.Testing.TestPluginArtifactStore _store = new();
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _repoId = Guid.NewGuid();
    private readonly MLDsa _key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
    private string PublicKeyBase64 => Convert.ToBase64String(_key.ExportMLDsaPublicKey());
    private readonly int _major = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;

    public PluginRepositoryServiceBuildsInstallTests()
    {
        _db = TestDbContextFactory.Create(_dbName);
        TestPoolRows.AddDefault(_db);
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.IntegrationsManage]));
        _authz = authz;
    }

    private readonly IAuthorizationService _authz;

    public void Dispose()
    {
        _db.Dispose();
        _key.Dispose();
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

    private sealed record Built(string Framework, byte[] Dll, string? Hash = null, bool Signed = true);

    private static (byte[] Layer, string Manifest) Layer(
        MLDsa key, IReadOnlyList<Built> builds, params (string Name, string Content)[] extra)
    {
        var elements = new List<string>();
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (var build in builds)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{build.Framework}/{Entry}")
                    { DataStream = new MemoryStream(build.Dll) });
                elements.Add($"{{\"targetFramework\":\"{build.Framework}\",\"sha256\":\"{build.Hash ?? Hex(build.Dll)}\",\"minSdkVersion\":\"1.4.0\"}}");
            }
            foreach (var (name, content) in extra)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }
        var unsigned = $$"""
        {"pluginTypeId":"{{TypeId}}","version":"{{Version}}","displayName":"Fixture","dllAssetName":"{{Entry}}","declared":{{PluginFixtureEntry.DeclaredSection}},"builds":[{{string.Join(",", elements)}}]}
        """;
        var layer = output.ToArray();
        var scratch = Directory.CreateTempSubdirectory("reeve-builds-sign").FullName;
        try
        {
            TarFile.ExtractToDirectory(new MemoryStream(layer), scratch, overwriteFiles: true);
            var root = JsonNode.Parse(unsigned)!.AsObject();
            for (var i = 0; i < builds.Count; i++)
            {
                if (!builds[i].Signed)
                    continue;
                var framework = builds[i].Framework;
                var payload = PluginBuildDigest.Payload(
                    PluginBuildDigest.Compute(Path.Combine(scratch, framework), Entry).Digest,
                    PluginManifestDigest.Compute(unsigned, framework));
                root["builds"]![i]!["signature"] = Convert.ToBase64String(key.SignData(payload));
            }

            return (layer, root.ToJsonString());
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static byte[] Replacing(byte[] layer, string entryName, byte[] replacement)
    {
        using var output = new MemoryStream();
        using (var reader = new TarReader(new MemoryStream(layer)))
        using (var writer = new TarWriter(output, leaveOpen: true))
            while (reader.GetNextEntry() is { } entry)
            {
                using var content = new MemoryStream();
                entry.DataStream?.CopyTo(content);
                writer.WriteEntry(new PaxTarEntry(entry.EntryType, entry.Name)
                    { DataStream = new MemoryStream(entry.Name == entryName ? replacement : content.ToArray()) });
            }
        return output.ToArray();
    }

    private (byte[] Layer, string Manifest) GoodLayer() => Layer(_key,
        [new Built($"net{_major - 1}.0", Assembly("Fixture", _major - 1)), new Built($"net{_major}.0", Assembly("Fixture", _major))]);

    private void Seed(byte[] layer, string manifest, PluginRepositoryProvider provider = PluginRepositoryProvider.Oci, bool withKey = true)
    {
        var existing = _db.PluginRepositoryReleases.SingleOrDefault(r => r.RepositoryId == _repoId);
        var digest = Hex(layer);
        if (existing is null)
        {
            var repo = new PluginRepository(_repoId, $"{OciHost}/fixture", "Fixture", null, true, provider, _actor, DateTimeOffset.UnixEpoch);
            if (withKey) repo.SetSigningKey(PublicKeyBase64, null);
            _db.PluginRepositories.Add(repo);
            _db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), _repoId, Version,
                DateTimeOffset.UnixEpoch, manifest, $"{OciHost}/fixture:{Version}", digest, false, DateTimeOffset.UnixEpoch));
        }
        else
        {
            existing.Update(manifest, existing.AssetDownloadUrl, digest, existing.ReleasedAtUtc, false);
        }
        _db.SaveChanges();
        _oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(layer));
    }

    private static InstallPluginFromRepositoryRequest Request() =>
        new(Version, "Fixture", AcknowledgedAnomalies: ["unsigned_install"]);

    private async Task<PluginInstallFailedException> InstallRefused()
    {
        var act = () => CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        return (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
    }

    private async Task NothingIsRecordedAsync(byte[] layer)
    {
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        (await _store.GetAsync(Hex(layer))).Should().BeNull("a refused layer is not kept for the replicas and pools");
    }

    private async Task TheRecordHoldsAsync(byte[] layer, string manifest)
    {
        var record = await _db.PluginInstallations.AsNoTracking().SingleAsync();
        record.ArtifactSha256.Should().Be(Hex(layer), "the stored artefact of a list is the layer");
        System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(record.ArtifactManifestJson!), System.Text.Json.Nodes.JsonNode.Parse(manifest))
            .Should().BeTrue("the record holds the document that was released");
        (await _store.GetAsync(Hex(layer))).Should().Equal(layer);
    }

    [Fact]
    public async Task A_two_build_layer_installs_with_both_builds_verified_and_its_layer_stored()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);

        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        await TheRecordHoldsAsync(layer, manifest);
        var record = await _db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be(PublicKeyBase64);
    }

    private async Task<NativeEntryReading> JudgeInstalledAsync() =>
        new NativePluginCatalogue(HostRuntimeVersion.Current, Options.Create(new PluginsOptions { RequireSignature = true }))
            .Judge(await _db.PluginInstallations.AsNoTracking().SingleAsync());

    [Fact]
    public async Task A_two_build_install_is_offered_on_the_build_the_runtime_selects_under_RequireSignature()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        var entry = (await JudgeInstalledAsync()).Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;

        var build = entry.Build.Should().BeOfType<PluginBuildRef.Artifact>().Subject;
        build.ArtifactSha256.Should().Be(Hex(layer));
        build.EntryRelativePath.Should().Be($"net{_major}.0/{Entry}");
    }

    [Fact]
    public async Task A_two_build_install_whose_repository_was_removed_is_still_offered_under_RequireSignature()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        _db.PluginRepositories.Remove(await _db.PluginRepositories.SingleAsync(r => r.Id == _repoId));
        await _db.SaveChangesAsync();
        (await _db.PluginRepositoryReleases.CountAsync()).Should().Be(0, "the release rows go with their repository");

        (await JudgeInstalledAsync()).Should().BeOfType<NativeEntryReading.Found>();
    }

    [Fact]
    public async Task A_two_build_layer_with_one_wrong_hash_is_refused_and_recorded_nowhere()
    {
        var (layer, manifest) = Layer(_key, [
            new Built($"net{_major - 1}.0", Assembly("Fixture", _major - 1)),
            new Built($"net{_major}.0", Assembly("Fixture", _major), Hash: new string('0', 64))]);
        Seed(layer, manifest);

        (await InstallRefused()).Reason.Should().Be("invalid_build");

        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task A_build_whose_hash_differs_from_its_claim_refuses_the_install_and_audits_it()
    {
        var (layer, manifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Fixture", _major), Hash: new string('0', 64))]);
        Seed(layer, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        await NothingIsRecordedAsync(layer);
        await _audit.Received().WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reinstall_of_the_same_version_that_is_refused_leaves_the_installed_layer_in_place()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        var (bad, badManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Other", _major), Hash: new string('1', 64))]);
        Seed(bad, badManifest);
        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        await TheRecordHoldsAsync(layer, manifest);
    }

    [Fact]
    public async Task A_layer_missing_a_declared_build_directory_is_refused_as_a_missing_entry_point()
    {
        var (_, manifest) = GoodLayer();
        var (partial, _) = Layer(_key, [new Built($"net{_major}.0", Assembly("Fixture", _major))]);
        Seed(partial, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("entrypoint_missing");
        await NothingIsRecordedAsync(partial);
    }

    [Fact]
    public async Task A_layer_carrying_a_manifest_below_its_top_is_refused()
    {
        var (layer, manifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Fixture", _major))],
            ($"net{_major}.0/reeve-plugin.json", "{}"));
        Seed(layer, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain("reeve-plugin.json");
        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task A_list_whose_every_build_needs_a_newer_runtime_than_the_host_runs_is_refused_naming_it()
    {
        var (layer, manifest) = Layer(_key, [new Built($"net{_major + 1}.0", Assembly("Fixture", _major + 1))]);
        Seed(layer, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("target_framework_unsupported");
        refusal.Message.Should().Contain($".NET {_major + 1}");
        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task A_release_channel_that_downloads_one_dll_refuses_a_list_manifest()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest, PluginRepositoryProvider.GitHub);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        await NothingIsRecordedAsync(layer);
        await _oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    private void SeedFlatLayerWithWrongEntryHash()
    {
        var dll = Assembly("Flat", _major);
        var flatManifest = $$"""
        {"pluginTypeId":"{{TypeId}}","version":"{{Version}}","displayName":"Fixture","dllAssetName":"{{Entry}}","minSdkVersion":"{{DeclaredManifests.MinSdkVersion}}","declared":{{PluginFixtureEntry.DeclaredSection}},"sha256":"{{new string('3', 64)}}"}
        """;
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Entry) { DataStream = new MemoryStream(dll) });
        Seed(output.ToArray(), flatManifest);
    }

    [Fact]
    public async Task A_flat_layer_whose_entry_hash_differs_from_the_manifest_is_refused_on_install()
    {
        SeedFlatLayerWithWrongEntryHash();

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
    }

    private static InstallPluginFromRepositoryRequest AcknowledgingCodeChange() =>
        new(Version, "Fixture", AcknowledgedAnomalies: ["unsigned_install", "code_changed_same_version"]);

    [Fact]
    public async Task A_same_version_reinstall_with_different_code_asks_for_confirmation_and_keeps_the_installed_layer()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var (changed, changedManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Changed", _major))]);
        Seed(changed, changedManifest);

        var act = () => CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>()).Which;
        thrown.Anomalies.Select(a => a.Code).Should().Contain("code_changed_same_version");
        await TheRecordHoldsAsync(layer, manifest);
    }

    [Fact]
    public async Task A_confirmed_same_version_reinstall_records_the_new_layer()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var (changed, changedManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Changed", _major))]);
        Seed(changed, changedManifest);

        await CreateService().InstallAsync(_actor, _repoId, AcknowledgingCodeChange(), cancellationToken: CancellationToken.None);

        await TheRecordHoldsAsync(changed, changedManifest);
    }

    private static readonly string OwnPlatform = HostRuntimeVersion.Current.RuntimeIdentifier!;

    private static readonly string OtherPlatform = PluginRuntimeIdentifiers.All.Single(platform => platform != OwnPlatform);

    [Fact]
    public async Task A_signed_executable_installs_and_is_offered_on_the_build_of_the_platform_of_the_host_under_RequireSignature()
    {
        var package = new NativePackage().Built();
        var (layer, manifest) = (package.Layer(), package.Manifest(_key));
        Seed(layer, manifest);

        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        await TheRecordHoldsAsync(layer, manifest);
        var record = await _db.PluginInstallations.AsNoTracking().SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be(PublicKeyBase64);
        var entry = (await JudgeInstalledAsync()).Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;
        entry.Declared.Factory!.DisplayName.Should().Be("Acme Switch");
        var build = entry.Build.Should().BeOfType<PluginBuildRef.Artifact>().Subject;
        build.ArtifactSha256.Should().Be(Hex(layer));
        build.EntryRelativePath.Should().Be($"{OwnPlatform}/{NativePackage.Executable}");
    }

    [Fact]
    public async Task An_executable_is_checked_in_the_pool_on_the_build_of_the_platform_of_the_host_before_it_is_recorded()
    {
        var package = new NativePackage().Built();
        Seed(package.Layer(), package.Manifest(_key));
        var pool = Substitute.For<IPooledTypeVerification>();
        PooledTypeSource? asked = null;
        pool.EnsureAsync(Arg.Any<string>(), Arg.Do<PooledTypeSource>(source => asked = source), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(PooledPluginCallException.OfVerification(PluginCallCodes.DeclarationMismatch, "The executable declares another type.")));

        var act = () => CreateService(TestPoolChecks.Over(pool)).InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Message.Should().Contain("declares another type");
        asked!.Build.Should().BeOfType<PluginBuildRef.Artifact>().Which.EntryRelativePath.Should().Be($"{OwnPlatform}/{NativePackage.Executable}");
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_executable_without_a_build_for_the_host_is_refused_naming_both_platforms()
    {
        var package = new NativePackage { RuntimeIdentifiers = [OtherPlatform] }.Built();
        var layer = package.Layer();
        Seed(layer, package.Manifest(_key));

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("runtime_identifier_unsupported");
        refusal.Message.Should().Contain(OtherPlatform).And.Contain(OwnPlatform);
        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task A_layer_whose_build_for_another_platform_is_no_executable_of_it_is_refused()
    {
        var package = new NativePackage().Built().With($"{OtherPlatform}/{NativePackage.Executable}", NativePackage.Elf(OwnPlatform));
        var layer = package.Layer();
        Seed(layer, package.Manifest(_key));

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(OtherPlatform);
        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task An_executable_that_needs_a_newer_glibc_than_the_pool_has_is_refused_naming_both_versions()
    {
        var package = new NativePackage().Built().With($"{OwnPlatform}/{NativePackage.Executable}", NativePackage.Elf(OwnPlatform, glibc: "2.99"));
        var layer = package.Layer();
        Seed(layer, package.Manifest(_key));

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain("glibc 2.99").And.Contain($"glibc {NativeBuildCheck.HostGlibc}");
        await NothingIsRecordedAsync(layer);
    }

    [Fact]
    public async Task A_same_version_reinstall_of_an_executable_with_different_code_asks_for_confirmation()
    {
        var package = new NativePackage().Built();
        var (layer, manifest) = (package.Layer(), package.Manifest(_key));
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var changed = new NativePackage().Built(marker: 1);
        Seed(changed.Layer(), changed.Manifest(_key));

        var act = () => CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>()).Which.Anomalies.Select(anomaly => anomaly.Code)
            .Should().Equal("code_changed_same_version");
        await TheRecordHoldsAsync(layer, manifest);
    }

    [Fact]
    public async Task The_releases_say_why_an_executable_does_not_run_on_the_platform_of_the_host()
    {
        var package = new NativePackage { RuntimeIdentifiers = [OtherPlatform] }.Built();
        Seed(package.Layer(), package.Manifest(_key));

        var release = (await CreateService().ListReleasesAsync(_actor, _repoId)).Should().ContainSingle().Subject;

        release.PlatformRefusal.Should().Contain(OtherPlatform).And.Contain(OwnPlatform);
    }

    [Fact]
    public async Task The_releases_have_no_platform_refusal_for_an_executable_that_runs_here_and_for_a_dotnet_plugin_that_does_not()
    {
        var package = new NativePackage().Built();
        Seed(package.Layer(), package.Manifest(_key));
        var executable = (await CreateService().ListReleasesAsync(_actor, _repoId)).Single();
        var (layer, manifest) = Layer(_key, [new Built($"net{_major + 1}.0", Assembly("Fixture", _major + 1))]);
        Seed(layer, manifest);

        var dotnet = (await CreateService().ListReleasesAsync(_actor, _repoId)).Single();

        executable.PlatformRefusal.Should().BeNull();
        dotnet.PlatformRefusal.Should().BeNull();
    }

    private PluginRepositoryService CreateService(PluginPoolCheck? poolCheck = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost, "github.com"] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            _db,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new DbTrustedKeysSource(_db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(_db),
            _authz,
            _audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IInstanceConfigReader>(),
            Substitute.For<IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            _oci,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            _store,
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(_db),
            poolCheck: poolCheck ?? Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.IntegrationTests.Workloads.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
