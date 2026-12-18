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
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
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
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-builds-install-" + Guid.NewGuid().ToString("N"));
    private readonly MLDsa _key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
    private string PublicKeyBase64 => Convert.ToBase64String(_key.ExportMLDsaPublicKey());
    private readonly int _major = Reeve.Application.Versioning.HostRuntimeVersion.Current.Major;
    private string PluginsRoot => Path.Combine(_root, "plugins");
    private string StagingRoot => Path.Combine(PluginsRoot, PluginLayerStaging.DirectoryName);
    private string VersionDir => Path.Combine(PluginsRoot, _repoId.ToString("D"), Version);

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
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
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

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .ToDictionary(f => Path.GetRelativePath(dir, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))))
            : [];

    private static InstallPluginFromRepositoryRequest Request() =>
        new(Version, "Fixture", AcknowledgedAnomalies: ["unsigned_install"]);

    private async Task<PluginInstallFailedException> InstallRefused()
    {
        var act = () => CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        return (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
    }

    private async Task ManifestOnDiskIsTheStoredOneAsync(string seeded)
    {
        var onDisk = File.ReadAllText(Path.Combine(VersionDir, "reeve-plugin.json"));
        onDisk.Should().Be((await _db.PluginRepositoryReleases.AsNoTracking().SingleAsync()).ManifestJson);
        System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(onDisk), System.Text.Json.Nodes.JsonNode.Parse(seeded))
            .Should().BeTrue("the file is the document that was released");
    }

    private void StagingRootIsEmpty() =>
        (Directory.Exists(StagingRoot) ? Directory.EnumerateFileSystemEntries(StagingRoot) : []).Should().BeEmpty(
            "every refusal deletes its staging directory");

    [Fact]
    public async Task A_two_build_layer_installs_with_both_builds_verified_and_nothing_left_in_staging()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);

        var response = await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        Snapshot(VersionDir).Keys.Should().BeEquivalentTo(
            Path.Combine($"net{_major - 1}.0", Entry), Path.Combine($"net{_major}.0", Entry), "reeve-plugin.json", ".artifact-sha256");
        File.ReadAllText(Path.Combine(VersionDir, ".artifact-sha256")).Should().Be(Hex(layer));
        await ManifestOnDiskIsTheStoredOneAsync(manifest);
        response.AssemblyPath.Should().Be(VersionDir, "a list has no single assembly; the version directory is where it lives");
        var record = await _db.PluginInstallations.SingleAsync();
        record.SignatureStatus.Should().Be(SignatureStatus.Verified);
        record.VerifyingPublicKeyMlDsa65.Should().Be(PublicKeyBase64);
        record.ArtifactSha256.Should().Be(Hex(layer), "the stored artefact of a list is the layer");
        (await _store.GetAsync(Hex(layer))).Should().Equal(layer);
        StagingRootIsEmpty();
    }

    private static Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories InertFactories()
    {
        var replicas = Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolReplicas>();
        var ssrf = Options.Create(new Reeve.Infrastructure.Security.SsrfGuardOptions());
        var grants = new Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressGrants(NullLogger<Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressGrants>.Instance);
        var guard = new Reeve.Infrastructure.Security.SsrfGuard(
            ssrf, NullLogger<Reeve.Infrastructure.Security.SsrfGuard>.Instance, Reeve.Infrastructure.Security.HostTlsTrust.None,
            Reeve.Infrastructure.Security.CertificateRejectionAlertReporter.None);
        var proxy = new Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressProxy(
            grants, guard, ssrf, Options.Create(new Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions()),
            new Reeve.Application.Bootstrap.SafeModeState(false, null), TimeProvider.System,
            NullLogger<Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressProxy>.Instance);
        return new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories(
            Reeve.Tests.Shared.InertTypeVerification.Instance,
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance),
            Reeve.Tests.Shared.InertFileOffers.Instance,
            replicas,
            new Reeve.Tests.Shared.FixedPoolAssignments(),
            new Reeve.Infrastructure.Plugins.Pools.PoolCalls(() => replicas),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings(),
            TimeProvider.System,
            new Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressAccess(grants, proxy, ssrf, NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginGrantStore>(), NSubstitute.Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>()),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions()),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledCallBudgets(
                Options.Create(new Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions()),
                Options.Create(new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions())),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles(TimeProvider.System, NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles>.Instance),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity("test-replica"), _ => true));
    }

    private PluginsOptions BootOptions(bool requireSignature) =>
        new() { PluginsDirectory = PluginsRoot, RequireSignature = requireSignature };

    private InstalledPluginFiles BootLoader(bool requireSignature)
    {
        var provider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddDbContext<ReeveDbContext>(o => o
                .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_dbName))
                .UseTimescaleDb())
            .AddSingleton(_audit).BuildServiceProvider();
        return new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance,
            provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Options.Create(BootOptions(requireSignature)),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(provider.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>()));
    }

    private string[] Boot(bool requireSignature) => BootAndReport(requireSignature).Reasons;

    private (string[] Reasons, bool Loaded) BootAndReport(bool requireSignature)
    {
        var ledger = new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger();
        var options = BootOptions(requireSignature);
        var loader = BootLoader(requireSignature);
        Reeve.Infrastructure.Plugins.NativePluginBootReader.Read(
            options,
            loader,
            new Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue(
                loader, NullLogger<InstalledPluginFiles>.Instance, Reeve.Application.Versioning.HostRuntimeVersion.Current, options),
            InertFactories(),
            ledger,
            NullLogger<InstalledPluginFiles>.Instance);
        return ([.. ledger.Occurrences.Select(occurrence => occurrence.Reason)], ledger.FactoryVersions.ContainsKey(TypeId));
    }

    private void BootsLoaded(string because)
    {
        var (reasons, loaded) = BootAndReport(requireSignature: true);
        reasons.Should().NotContain(reason => reason.StartsWith("signature_rejected", StringComparison.Ordinal), because)
            .And.NotContain(reason => reason.StartsWith("not_a_managed_assembly", StringComparison.Ordinal), because);
        loaded.Should().BeTrue(because);
    }

    [Fact]
    public async Task A_two_build_install_boots_on_the_build_the_runtime_selects_and_keeps_its_verified_status_across_reboots()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        BootsLoaded("the first boot verifies the selected build");
        BootsLoaded("a second boot judges the same build the same way");

        File.WriteAllBytes(Path.Combine(VersionDir, $"net{_major - 1}.0", Entry), Assembly("Replaced", _major - 1));
        BootsLoaded("the other build is not judged");
        File.WriteAllBytes(Path.Combine(VersionDir, $"net{_major}.0", Entry), Assembly("Replaced", _major));
        var refused = BootAndReport(requireSignature: true);
        refused.Reasons.Should().Contain(reason => reason.StartsWith("signature_rejected", StringComparison.Ordinal))
            .And.NotContain(reason => reason.StartsWith("not_a_managed_assembly", StringComparison.Ordinal));
        refused.Loaded.Should().BeFalse("a rejected build never reaches the factory scan");
    }

    [Fact]
    public async Task A_two_build_install_whose_repository_was_removed_still_boots_under_RequireSignature()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        _db.PluginRepositories.Remove(await _db.PluginRepositories.SingleAsync(r => r.Id == _repoId));
        await _db.SaveChangesAsync();
        (await _db.PluginRepositoryReleases.CountAsync()).Should().Be(0, "the release rows go with their repository");

        BootsLoaded("the record's own signature and key verify the build");

        File.WriteAllBytes(Path.Combine(VersionDir, $"net{_major}.0", Entry), Assembly("Replaced", _major));
        Boot(requireSignature: true).Should().Contain(reason => reason.StartsWith("signature_rejected", StringComparison.Ordinal), "the stored key still judges the build");
    }

    [Fact]
    public async Task A_refused_two_build_install_leaves_nothing_a_boot_can_load()
    {
        var (layer, manifest) = Layer(_key, [
            new Built($"net{_major - 1}.0", Assembly("Fixture", _major - 1)),
            new Built($"net{_major}.0", Assembly("Fixture", _major), Hash: new string('0', 64))]);
        Seed(layer, manifest);

        (await InstallRefused()).Reason.Should().Be("invalid_build");

        InstalledPluginManifest.ScanInstallRoot(PluginsRoot).Should().BeEmpty();
        InstalledPluginManifest.FindConventionAssemblies(PluginsRoot, [], null).Should().BeEmpty();
        Boot(requireSignature: true).Should().BeEmpty();
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_build_whose_hash_differs_from_its_claim_refuses_the_install_and_leaves_no_file_anywhere()
    {
        var (layer, manifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Fixture", _major), Hash: new string('0', 64))]);
        Seed(layer, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        Directory.Exists(VersionDir).Should().BeFalse("nothing reaches the version directory before every check passed");
        StagingRootIsEmpty();
        (await _db.PluginInstallations.CountAsync()).Should().Be(0);
        await _audit.Received().WriteAsync(Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reinstall_of_the_same_version_that_is_refused_leaves_the_live_version_directory_byte_identical()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var live = Snapshot(VersionDir);

        var (bad, badManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Other", _major), Hash: new string('1', 64))]);
        Seed(bad, badManifest);
        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        Snapshot(VersionDir).Should().BeEquivalentTo(live);
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_layer_missing_a_declared_build_directory_is_refused_as_a_missing_entry_point()
    {
        var (_, manifest) = GoodLayer();
        var (partial, _) = Layer(_key, [new Built($"net{_major}.0", Assembly("Fixture", _major))]);
        Seed(partial, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("entrypoint_missing");
        Directory.Exists(VersionDir).Should().BeFalse();
        StagingRootIsEmpty();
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
        Directory.Exists(VersionDir).Should().BeFalse();
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_list_whose_every_build_needs_a_newer_runtime_than_the_host_runs_is_refused_naming_it()
    {
        var (layer, manifest) = Layer(_key, [new Built($"net{_major + 1}.0", Assembly("Fixture", _major + 1))]);
        Seed(layer, manifest);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("target_framework_unsupported");
        refusal.Message.Should().Contain($".NET {_major + 1}");
        Directory.Exists(VersionDir).Should().BeFalse();
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_release_channel_that_downloads_one_dll_refuses_a_list_manifest()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest, PluginRepositoryProvider.GitHub);

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        Directory.Exists(VersionDir).Should().BeFalse();
        await _oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_restore_from_the_cluster_artifact_store_reproduces_the_installed_directory()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var installed = Snapshot(VersionDir);
        Directory.Delete(VersionDir, recursive: true);
        _oci.ClearReceivedCalls();

        var dir = await CreateService().EnsureArtifactPresentAsync(_repoId, Version, CancellationToken.None);

        dir.Should().Be(VersionDir);
        Snapshot(VersionDir).Should().BeEquivalentTo(installed);
        await _oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_re_pull_from_the_repository_reproduces_the_installed_directory_and_an_entry_that_fails_its_file_hash_leaves_nothing()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var installed = Snapshot(VersionDir);
        Directory.Delete(VersionDir, recursive: true);
        await _store.DeleteAsync(Hex(layer));

        await CreateService().EnsureArtifactPresentAsync(_repoId, Version, CancellationToken.None);
        Snapshot(VersionDir).Should().BeEquivalentTo(installed);

        Directory.Delete(VersionDir, recursive: true);
        await _store.DeleteAsync(Hex(layer));
        var altered = Replacing(layer, $"net{_major}.0/{Entry}", Assembly("Altered", _major));
        _oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(altered));
        var act = () => CreateService().EnsureArtifactPresentAsync(_repoId, Version, CancellationToken.None);
        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("invalid_build");
        Directory.Exists(VersionDir).Should().BeFalse("a restore that fails a check promotes nothing");
        StagingRootIsEmpty();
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
    public async Task A_flat_layer_whose_entry_hash_differs_from_the_manifest_is_refused_on_a_re_pull()
    {
        SeedFlatLayerWithWrongEntryHash();

        var act = () => CreateService().EnsureArtifactPresentAsync(_repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("invalid_build");
        Directory.Exists(VersionDir).Should().BeFalse();
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_flat_layer_whose_entry_hash_differs_from_the_manifest_is_refused_on_install()
    {
        SeedFlatLayerWithWrongEntryHash();

        var refusal = await InstallRefused();

        refusal.Reason.Should().Be("invalid_build");
        Directory.Exists(VersionDir).Should().BeFalse();
        StagingRootIsEmpty();
    }

    private static InstallPluginFromRepositoryRequest AcknowledgingCodeChange() =>
        new(Version, "Fixture", AcknowledgedAnomalies: ["unsigned_install", "code_changed_same_version"]);

    [Fact]
    public async Task A_same_version_reinstall_with_different_code_asks_for_confirmation_and_keeps_the_live_files()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var live = Snapshot(VersionDir);
        var (changed, changedManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Changed", _major))]);
        Seed(changed, changedManifest);

        var act = () => CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>()).Which;
        thrown.Anomalies.Select(a => a.Code).Should().Contain("code_changed_same_version");
        Snapshot(VersionDir).Should().BeEquivalentTo(live, "nothing reaches the live version directory before the operator confirms");
        StagingRootIsEmpty();
    }

    [Fact]
    public async Task A_confirmed_same_version_reinstall_leaves_exactly_the_new_layer_and_none_of_the_old()
    {
        var (layer, manifest) = GoodLayer();
        Seed(layer, manifest);
        await CreateService().InstallAsync(_actor, _repoId, Request(), cancellationToken: CancellationToken.None);
        var (changed, changedManifest) = Layer(_key, [new Built($"net{_major}.0", Assembly("Changed", _major))]);
        Seed(changed, changedManifest);

        await CreateService().InstallAsync(_actor, _repoId, AcknowledgingCodeChange(), cancellationToken: CancellationToken.None);

        Snapshot(VersionDir).Keys.Should().BeEquivalentTo(Path.Combine($"net{_major}.0", Entry), "reeve-plugin.json", ".artifact-sha256");
        File.ReadAllText(Path.Combine(VersionDir, ".artifact-sha256")).Should().Be(Hex(changed));
        await ManifestOnDiskIsTheStoredOneAsync(changedManifest);
        (await _db.PluginInstallations.SingleAsync()).ArtifactSha256.Should().Be(Hex(changed));
        StagingRootIsEmpty();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            CustomPluginsDirectory = PluginsRoot,
        });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost, "github.com"] }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance);
        var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, TypeId, null));

        return new PluginRepositoryService(
            _db, new DbTrustedKeysSource(_db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(_db),
            _authz,
            _audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<IInstanceConfigReader>(),
            Substitute.For<IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            _oci,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            nativeRegistrar,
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
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
