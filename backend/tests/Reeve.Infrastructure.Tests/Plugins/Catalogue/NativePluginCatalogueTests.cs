using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Tests.Plugins.Catalogue;

public sealed class NativePluginCatalogueTests
{
    private const string TypeId = "acme.driver";

    private static string FloorAboveHost => $"{LoadedSdkVersion.Current.Major}.{LoadedSdkVersion.Current.Minor + 1}.0";

    private static NativePluginCatalogue Catalogue(bool requireSignature = false) =>
        new(HostRuntimeVersion.Current, Options.Create(new PluginsOptions { RequireSignature = requireSignature }));

    private static PluginInstallation Row(string? manifestJson, string pluginTypeId = TypeId, string? digest = StoredPlugins.Digest)
    {
        var row = new PluginInstallation(Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);
        row.SetArtifactSnapshot(digest, manifestJson);
        return row;
    }

    [Fact]
    public void A_row_is_an_entry_with_its_stored_build_and_declaration_and_grants_nothing_once_the_row_is_gone()
    {
        var manifest = StoredPlugins.Manifest(TypeId);
        manifest["permissions"] = new System.Text.Json.Nodes.JsonArray("devices.read");
        var row = Row(manifest.ToJsonString());

        var entry = Catalogue().Judge(row).Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;

        entry.PluginTypeId.Should().Be(TypeId);
        entry.Version.Should().Be("1.0.0");
        entry.Declared.Factory!.DisplayName.Should().Be(StoredPlugins.DisplayName);
        entry.RequestedFallback.Codes.Should().BeEmpty();
        var build = entry.Build.Should().BeOfType<PluginBuildRef.Artifact>().Subject;
        build.ArtifactSha256.Should().Be(StoredPlugins.Digest);
        build.RepositoryId.Should().Be(row.RepositoryId);
        build.EntryRelativePath.Should().Be(StoredPlugins.EntryAssembly);
    }

    public static TheoryData<string?, string?, string> RowsWithoutStoredContent => new()
    {
        { null, StoredPlugins.Digest, NativePluginRefusals.NotStored },
        { "{}", null, NativePluginRefusals.NotStored },
        { "not json", StoredPlugins.Digest, NativePluginRefusals.ManifestUnreadable },
        { StoredPlugins.Manifest("acme.other").ToJsonString(), StoredPlugins.Digest, NativePluginRefusals.ManifestUnreadable },
    };

    [Theory]
    [MemberData(nameof(RowsWithoutStoredContent))]
    public void A_row_whose_stored_content_cannot_be_used_is_refused_and_says_to_install_the_plugin_again(
        string? manifestJson, string? digest, string code)
    {
        var refusal = Refusal(Catalogue().Judge(Row(manifestJson, digest: digest)));

        refusal.Code.Should().Be(code);
        refusal.Problem.Should().Contain("Install the plugin again");
    }

    [Fact]
    public void A_manifest_without_a_declaration_is_refused_with_its_reason()
    {
        var manifest = StoredPlugins.Manifest(TypeId);
        manifest.Remove("declared");

        Refusal(Catalogue().Judge(Row(manifest.ToJsonString()))).Code.Should().Be(PluginManifestReasons.DeclarationMissing);
    }

    [Fact]
    public void A_reserved_type_id_is_refused()
    {
        var refusal = Refusal(Catalogue().Judge(Row(StoredPlugins.Manifest("instances").ToJsonString(), "instances")));

        refusal.Code.Should().Be(NativePluginRefusals.ReservedTypeId);
    }

    [Fact]
    public void A_floor_above_the_host_is_refused_as_curable_by_a_host_upgrade()
    {
        var manifest = StoredPlugins.Manifest(TypeId);
        manifest["minSdkVersion"] = FloorAboveHost;

        Refusal(Catalogue().Judge(Row(manifest.ToJsonString()))).UpgradeHostCures.Should().BeTrue();
    }

    [Fact]
    public void An_installation_that_requires_signatures_refuses_a_row_until_its_signature_is_verified()
    {
        var row = Row(StoredPlugins.Manifest(TypeId).ToJsonString());

        Refusal(Catalogue(requireSignature: true).Judge(row)).Code.Should().Be(NativePluginRefusals.SignatureRejected);

        row.SetSignature(SignatureStatus.Verified, "key-1");
        Catalogue(requireSignature: true).Judge(row).Should().BeOfType<NativeEntryReading.Found>();
    }

    private static NativePluginRefusal Refusal(NativeEntryReading reading) =>
        reading.Should().BeOfType<NativeEntryReading.Refused>().Subject.Refusal;

    [Fact]
    public void An_installed_executable_is_an_entry_on_the_build_of_the_platform_of_the_host()
    {
        var package = new NativePackage().Built();

        var entry = Catalogue().Judge(Row(package.Manifest(), NativePackage.TypeId))
            .Should().BeOfType<NativeEntryReading.Found>().Subject.Entry;

        var build = entry.Build.Should().BeOfType<PluginBuildRef.Artifact>().Subject;
        build.EntryRelativePath.Should().Be($"{HostRuntimeVersion.Current.RuntimeIdentifier}/{NativePackage.Executable}");
        build.AssemblySha256.Should().Be(NativePackage.Hash(NativePackage.Elf(HostRuntimeVersion.Current.RuntimeIdentifier!)));
    }

    [Fact]
    public void An_installed_executable_without_a_build_for_the_host_is_refused_naming_the_platforms()
    {
        var other = HostRuntimeVersion.Current.RuntimeIdentifier == NativePackage.X64 ? NativePackage.Arm64 : NativePackage.X64;
        var package = new NativePackage { RuntimeIdentifiers = [other] }.Built();

        var refusal = Refusal(Catalogue().Judge(Row(package.Manifest(), NativePackage.TypeId)));

        refusal.Code.Should().Be("runtime_identifier_unsupported");
        refusal.Problem.Should().Contain(other).And.Contain(HostRuntimeVersion.Current.RuntimeIdentifier!);
        refusal.UpgradeHostCures.Should().BeFalse();
    }
}
