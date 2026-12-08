using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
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
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginArtifactObjectStorageRePullTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string Version = "1.1.0";
    private const string LaterVersion = "2.0.0";
    private const string ModuleAssetName = "plugin.wasm";
    private const string AbiVersion = "1.0.0";
    private const string OciHost = "registry.example";
    private const string GitHubSlug = "acme/zigbee2mqtt";
    private const string GitHubAssetUrl =
        "https://github.com/acme/zigbee2mqtt/releases/download/v1.1.0/" + ModuleAssetName;

    private static readonly byte[] Module = WasmModule(0x11);

    private static readonly byte[] LaterModule = WasmModule(0x22);

    private static readonly byte[] LayerBlob = TarWith(ModuleAssetName, Module);

    private static readonly string ModuleDigest = Sha256Hex(Module);

    private static readonly string LaterModuleDigest = Sha256Hex(LaterModule);

    private static readonly string LayerBlobDigest = Sha256Hex(LayerBlob);

    private readonly FakeObjectStorage storage = new();
    private readonly ReeveDbContext db;
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly CountingAssetHandler assetHandler = new(Module);
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginArtifactObjectStorageRePullTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-repull-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(LayerBlob));
        ociClient.ClearReceivedCalls();
    }

    public void Dispose()
    {
        db.Dispose();
        assetHandler.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Serves_the_stored_artifact_without_reaching_the_repository()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await StoreAsync(LayerBlobDigest, LayerBlob);

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        await ociClient.DidNotReceiveWithAnyArgs()
            .PullBlobAsync(default!, default!, default, default, default);
        assetHandler.Requests.Should().Be(0, "no provider may be asked for bytes the cluster already holds");
        (await ReadModuleAsync(directory)).Should().Equal(Module);
        ReadInstalledManifest(directory).GetProperty("version").GetString().Should().Be(Version);
    }

    [Fact]
    public async Task Serves_the_stored_artifact_with_no_repository_or_release_row()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await StoreAsync(LayerBlobDigest, LayerBlob);
        await RemoveRepositoryAndReleasesAsync();

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
        ReadInstalledManifest(directory).GetProperty("moduleAssetName").GetString().Should().Be(ModuleAssetName);
    }

    [Fact]
    public async Task Does_not_serve_a_version_the_record_has_moved_past()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), GitHubAssetUrl, ModuleDigest);
        SeedInstallation(LaterVersion, LaterModuleDigest, ManifestJson(LaterVersion, LaterModuleDigest));
        await StoreAsync(LaterModuleDigest, LaterModule);

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
        ReadInstalledManifest(directory).GetProperty("version").GetString().Should().Be(Version);
    }

    [Fact]
    public async Task Falls_back_to_the_repository_and_repopulates_the_missing_object()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        await ociClient.Received(1).PullBlobAsync(
            OciReference(), "sha256:" + LayerBlobDigest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
        (await ReadModuleAsync(directory)).Should().Equal(Module);
        var stored = await storage.GetBytesAsync(PluginArtifactStore.KeyFor(LayerBlobDigest), CancellationToken.None);
        stored.Should().Equal(LayerBlob, "the next replica must find the artifact the cluster just paid to fetch");
    }

    [Fact]
    public async Task Refuses_a_repull_whose_release_now_names_other_bytes_than_were_installed()
    {
        var laterLayer = TarWith(ModuleAssetName, LaterModule);
        var laterLayerDigest = Sha256Hex(laterLayer);
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, LaterModuleDigest), OciReference(), laterLayerDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(laterLayer));

        var act = () => CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginRepositoryService.InstalledDigestChangedReason);
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        Directory.Exists(TargetDirectory(Version)).Should().BeFalse("a replica must not run other bytes under the installed version");
        (await storage.GetBytesAsync(PluginArtifactStore.KeyFor(laterLayerDigest), CancellationToken.None))
            .Should().BeNull("the cluster's copy is not seeded with bytes nobody installed");
    }

    [Fact]
    public async Task An_oci_repull_faces_the_wasm_signature_gate()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));

        var act = async () => await CreateService(requireSignatureWasm: true)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("signature_key_not_configured");
        File.Exists(ModulePath(TargetDirectory(Version))).Should().BeFalse("a refused artifact is never left behind");
    }

    [Fact]
    public async Task A_stored_oci_artifact_faces_the_wasm_signature_gate()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), SignatureStatus.Verified);
        await StoreAsync(LayerBlobDigest, LayerBlob);

        var act = async () => await CreateService(requireSignatureWasm: true)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("signature_key_not_configured");
        File.Exists(ModulePath(TargetDirectory(Version))).Should().BeFalse("a refused artifact is never left behind");
    }

    [Fact]
    public async Task A_store_timeout_while_repopulating_does_not_fail_the_repull()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        storage.PutFailure = new TaskCanceledException("the object store timed out");

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
    }

    [Fact]
    public async Task The_callers_own_cancel_while_repopulating_still_ends_the_repull()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        using var caller = new CancellationTokenSource();
        storage.PutFailure = new OperationCanceledException(caller.Token);
        storage.OnPut = caller.Cancel;

        var act = () => CreateService().EnsureArtifactPresentAsync(repoId, Version, caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Fails_as_before_with_neither_an_object_nor_a_repository_row()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await RemoveRepositoryAndReleasesAsync();

        var act = async () => await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("repository_not_found");
    }

    [Fact]
    public async Task The_stored_artifact_still_faces_the_real_gate_while_the_repository_exists()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), GitHubAssetUrl, ModuleDigest);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest), SignatureStatus.Verified);
        await StoreAsync(ModuleDigest, Module);

        var act = async () => await CreateService(requireSignatureWasm: true)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("signature_key_not_configured");
        File.Exists(ModulePath(TargetDirectory(Version))).Should().BeFalse("a refused artifact is never left behind");
    }

    [Fact]
    public async Task The_recorded_verdict_stands_in_only_once_no_key_can_be_resolved()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), GitHubAssetUrl, ModuleDigest);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest), SignatureStatus.Verified);
        await StoreAsync(ModuleDigest, Module);
        await RemoveRepositoryAndReleasesAsync();

        var directory = await CreateService(requireSignatureWasm: true)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned, "signature_key_not_configured")]
    [InlineData(SignatureStatus.Unknown, "signature_key_not_configured")]
    [InlineData(SignatureStatus.VerificationFailed, "signature_required")]
    public async Task A_recorded_verdict_short_of_verified_refuses_the_stored_artifact(SignatureStatus recorded, string code)
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), GitHubAssetUrl, ModuleDigest);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest), recorded);
        await StoreAsync(ModuleDigest, Module);
        await RemoveRepositoryAndReleasesAsync();

        var act = async () => await CreateService(requireSignatureWasm: true)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be(code);
        File.Exists(ModulePath(TargetDirectory(Version))).Should().BeFalse("a refused artifact is never left behind");
    }

    [Fact]
    public async Task A_repull_takes_its_candidates_from_the_trusted_keys_source()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        var source = new CountingTrustedKeysSource(new TrustedKeysConfig(
            [new TrustedKeyEntry(Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray()), "reeve", null)], []));

        var act = async () => await CreateService(requireSignatureWasm: true, trustedKeys: source)
            .EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be("signature_required",
            "the trusted key the source answers with was a candidate, so the refusal is about the missing signature and not about a missing key");
        source.Reads.Should().BeGreaterThan(0, "the restore asked the source for its candidates");
    }

    [Fact]
    public async Task Reuses_the_local_copy_whose_digest_marker_matches_the_installation()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await StoreAsync(LayerBlobDigest, LayerBlob);
        var service = CreateService();
        var directory = await service.EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);
        await File.WriteAllBytesAsync(ModulePath(directory), WasmModule(0x33));

        await service.EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(WasmModule(0x33), "the marker matches, so the copy on disk is kept");
    }

    [Fact]
    public async Task Refetches_the_local_copy_when_the_installation_now_names_other_bytes_under_the_same_version()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await StoreAsync(LayerBlobDigest, LayerBlob);
        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);
        (await ReadModuleAsync(directory)).Should().Equal(Module);
        var laterLayer = TarWith(ModuleAssetName, LaterModule);
        var laterLayerDigest = Sha256Hex(laterLayer);
        await StoreAsync(laterLayerDigest, laterLayer);
        var installation = await db.PluginInstallations.SingleAsync();
        installation.SetArtifactSnapshot(laterLayerDigest, ManifestJson(Version, LaterModuleDigest));
        await db.SaveChangesAsync();

        await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(LaterModule);
    }

    [Fact]
    public async Task Refetches_a_local_copy_with_no_marker_whose_manifest_is_not_the_installed_one()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await StoreAsync(LayerBlobDigest, LayerBlob);
        var directory = TargetDirectory(Version);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(ModulePath(directory), WasmModule(0x44));
        await File.WriteAllTextAsync(Path.Combine(directory, InstalledPluginManifest.FileName), ManifestJson(Version, LaterModuleDigest));

        await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
    }

    [Fact]
    public async Task Adopts_a_local_copy_with_no_marker_whose_manifest_is_the_installed_one_and_marks_it()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, ManifestJson(Version, ModuleDigest), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        var directory = TargetDirectory(Version);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(ModulePath(directory), WasmModule(0x44));
        await File.WriteAllTextAsync(Path.Combine(directory, InstalledPluginManifest.FileName), ManifestJson(Version, ModuleDigest));

        await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(WasmModule(0x44), "a pre-marker copy of the installed manifest is kept, not fetched again");
        (await File.ReadAllTextAsync(Path.Combine(directory, ".artifact-sha256"))).Should().Be(LayerBlobDigest);
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_replica_restores_an_installed_version_whose_declaration_has_a_problem()
    {
        var manifest = ManifestJson(Version, ModuleDigest).Replace("\"loader\"", "\"declared\": { \"schemaVersion\": 1 }, \"loader\"", StringComparison.Ordinal);
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, manifest, OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, manifest);
        await StoreAsync(LayerBlobDigest, LayerBlob);

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await ReadModuleAsync(directory)).Should().Equal(Module);
        var restored = InstalledPluginManifest.TryRead(directory);
        restored.Should().NotBeNull();
        restored!.Declared.Should().BeNull();
        restored.DeclaredProblem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_replica_restores_the_files_of_an_installed_plugin_without_a_declaration()
    {
        var assembly = await File.ReadAllBytesAsync(Reeve.Tests.Shared.PluginFixtureEntry.FilePath);
        var layer = TarWith("Installed.dll", assembly);
        var layerDigest = Sha256Hex(layer);
        var manifest = $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "version": "{{Version}}",
          "displayName": "Installed",
          "loader": "native",
          "dllAssetName": "Installed.dll",
          "minSdkVersion": "1.0.0",
          "sha256": "{{Sha256Hex(assembly)}}"
        }
        """;
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, manifest, OciReference(), layerDigest);
        SeedInstallation(Version, layerDigest, manifest);
        await StoreAsync(layerDigest, layer);

        var directory = await CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);

        (await File.ReadAllBytesAsync(Path.Combine(directory, "Installed.dll"))).Should().Equal(assembly);
        var restored = InstalledPluginManifest.TryRead(directory);
        restored.Should().NotBeNull();
        restored!.Declared.Should().BeNull();
        restored.DeclaredProblem.Should().BeNull();
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    private static string PreSplit(string manifest) =>
        manifest.Replace("\"loader\"", $"\"signature\": \"{Convert.ToBase64String(new byte[64])}\", \"loader\"", StringComparison.Ordinal);

    [Fact]
    public async Task A_pre_split_install_is_refused_with_the_named_reason_when_a_replica_holds_no_files_for_it()
    {
        var manifest = PreSplit(ManifestJson(Version, ModuleDigest));
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, manifest, OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, manifest);
        await StoreAsync(LayerBlobDigest, LayerBlob);

        var failure = await Assert.ThrowsAsync<PluginInstallFailedException>(
            () => CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None));

        failure.Reason.Should().Be("signature_retired");
        failure.Message.Should().Contain("Update the plugin");
        Directory.Exists(TargetDirectory(Version)).Should().BeFalse();
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_pre_split_install_is_refused_with_the_named_reason_when_the_files_are_already_on_disk()
    {
        var current = ManifestJson(Version, ModuleDigest);
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, current, OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, current);
        await StoreAsync(LayerBlobDigest, LayerBlob);
        var service = CreateService();
        var directory = await service.EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None);
        File.Exists(ModulePath(directory)).Should().BeTrue("the positive control: the same install restores while its manifest is current");

        var installation = await db.PluginInstallations.SingleAsync();
        installation.SetArtifactSnapshot(LayerBlobDigest, PreSplit(current));
        await db.SaveChangesAsync();

        var failure = await Assert.ThrowsAsync<PluginInstallFailedException>(
            () => service.EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None));

        failure.Reason.Should().Be("signature_retired");
        File.Exists(ModulePath(directory)).Should().BeTrue("a refused restore leaves what is on disk alone");
    }

    [Fact]
    public async Task A_pre_split_release_row_is_refused_with_the_named_reason_when_the_record_holds_no_manifest()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, PreSplit(ManifestJson(Version, ModuleDigest)), OciReference(), LayerBlobDigest);
        SeedInstallation(Version, null, null);

        var failure = await Assert.ThrowsAsync<PluginInstallFailedException>(
            () => CreateService().EnsureArtifactPresentAsync(repoId, Version, CancellationToken.None));

        failure.Reason.Should().Be("signature_retired");
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_update_baseline_of_a_pre_split_install_whose_files_are_gone_comes_from_the_manifest_the_installation_holds(bool recordHoldsManifest)
    {
        var manifest = PreSplit(ManifestJson(Version, ModuleDigest));
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, manifest, OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, recordHoldsManifest ? manifest : null);

        var previous = await CreateService().BuildPreviousSnapshotAsync(repoId, PluginTypeId, LaterVersion, CancellationToken.None);

        previous.Should().NotBeNull();
        previous!.SignedUnderRetiredAlgorithm.Should().BeTrue();
        previous.Version.Should().Be(Version);
        PluginUpdateAnomalyDetector.Detect(previous, new PluginSnapshot(
                PluginTypeId, ModuleAssetName, null, SignatureStatus.Unsigned, null, [], LaterVersion, new string('a', 64), Reeve.PluginAbstractions.PluginLoaderKind.Wasm))
            .Should().BeEmpty("a WASM candidate is not judged by signature_dropped, and nothing else differs");
        PluginUpdateAnomalyDetector.Detect(previous, new PluginSnapshot(
                PluginTypeId, "x.dll", null, SignatureStatus.Unsigned, null, [], LaterVersion, new string('a', 64)))
            .Should().Contain(a => a.Code == PluginAnomalyCodes.SignatureDropped);
    }

    [Fact]
    public async Task An_install_that_is_not_pre_split_and_has_no_files_gives_no_baseline_of_its_own()
    {
        var manifest = ManifestJson(Version, ModuleDigest);
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, manifest, OciReference(), LayerBlobDigest);
        SeedInstallation(Version, LayerBlobDigest, manifest);

        var previous = await CreateService().BuildPreviousSnapshotAsync(repoId, PluginTypeId, LaterVersion, CancellationToken.None);

        previous.Should().BeNull();
    }

    private sealed class CountingTrustedKeysSource(TrustedKeysConfig config) : ITrustedKeysSource
    {
        public int Reads { get; private set; }

        public Task<TrustedKeysConfig> ReadAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(config);
        }
    }

    private static string OciSlug() => $"{OciHost}/reeve-common-plugins/{PluginTypeId}";

    private static string OciReference() => $"{OciSlug()}:{Version}";

    private string TargetDirectory(string version)
        => Path.Combine(pluginsRoot, repoId.ToString("D"), version);

    private static string ModulePath(string directory) => Path.Combine(directory, ModuleAssetName);

    private static Task<byte[]> ReadModuleAsync(string directory)
        => File.ReadAllBytesAsync(ModulePath(directory));

    private static JsonElement ReadInstalledManifest(string directory)
        => JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Path.Combine(directory, InstalledPluginManifest.FileName)));

    private Task StoreAsync(string digest, byte[] content)
        => new PluginArtifactStore(storage).PutAsync(digest, content, CancellationToken.None);

    private void SeedRepository(PluginRepositoryProvider provider, string slug)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Zigbee2MQTT", null, true, provider, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void SeedRelease(string version, string manifestJson, string assetUrl, string sha256)
    {
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, manifestJson,
            assetUrl, sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void SeedInstallation(
        string version, string? artifactSha256, string? artifactManifestJson,
        SignatureStatus signatureStatus = SignatureStatus.Unsigned)
    {
        var installation = new PluginInstallation(repoId, PluginTypeId, version, actorId, DateTimeOffset.UnixEpoch);
        installation.SetSignature(signatureStatus, signatureStatus == SignatureStatus.Verified ? "a-key" : null);
        installation.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
        db.PluginInstallations.Add(installation);
        db.SaveChanges();
    }

    private async Task RemoveRepositoryAndReleasesAsync()
    {
        db.PluginRepositoryReleases.RemoveRange(await db.PluginRepositoryReleases.ToListAsync());
        db.PluginRepositories.RemoveRange(await db.PluginRepositories.ToListAsync());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static string Sha256Hex(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static byte[] WasmModule(byte filler)
    {
        var module = new byte[72];
        module[0] = 0x00; module[1] = 0x61; module[2] = 0x73; module[3] = 0x6D;
        module[4] = 0x01; module[5] = 0x00; module[6] = 0x00; module[7] = 0x00;
        Array.Fill(module, filler, 8, module.Length - 8);
        return module;
    }

    private static byte[] TarWith(string entryName, byte[] content)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(content, writable: false),
            };
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private static string ManifestJson(string version, string sha256) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{version}}",
      "displayName": "Zigbee2MQTT",
      "loader": "wasm",
      "moduleAssetName": "{{ModuleAssetName}}",
      "abiVersion": "{{AbiVersion}}",
      "minSdkVersion": "1.0.0",
      "sha256": "{{sha256}}"
    }
    """;

    private PluginRepositoryService CreateService(bool requireSignatureWasm = false, ITrustedKeysSource? trustedKeys = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            CustomPluginsDirectory = pluginsRoot,
            RequireSignatureWasm = requireSignatureWasm,
        });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost, "github.com"],
        }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>())
            .Returns(_ => new HttpClient(assetHandler, disposeHandler: false));
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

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
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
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
            new PluginArtifactStore(storage),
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

    private sealed class CountingAssetHandler(byte[] payload) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public Exception? PutFailure { get; set; }

        public Action? OnPut { get; set; }

        public ObjectStorageLimits Limits { get; set; } = new(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
            => Task.FromResult(objects.ContainsKey(key));

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
            => Task.FromResult<ObjectMetadata?>(objects.TryGetValue(key, out var payload)
                ? new ObjectMetadata(key, payload.LongLength, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
                : null);

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(objects.TryGetValue(key, out var payload) ? payload : null);

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
        {
            FailIfAsked();
            Store(key, data.ToArray());
            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
            => Task.FromResult<Stream?>(objects.TryGetValue(key, out var payload)
                ? new MemoryStream(payload, writable: false)
                : null);

        public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
        {
            FailIfAsked();
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, ct);
            Store(key, buffer.ToArray());
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
            => Task.FromResult(objects.Remove(key));

        public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            foreach (var key in objects.Keys)
            {
                if (keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    yield return key;
                }
            }
        }

        private void FailIfAsked()
        {
            if (PutFailure is null)
            {
                return;
            }

            OnPut?.Invoke();
            throw PutFailure;
        }

        private void Store(string key, byte[] payload)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            objects[key] = payload;
        }
    }
}
