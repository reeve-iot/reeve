using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VerifiedBuildFloorBoundTests : IDisposable
{
    private const string Entry = "Fixture.dll";
    private const string Framework = "net11.0";
    private readonly string layer = Directory.CreateTempSubdirectory("verified-floor").FullName;
    private readonly MlDsaTestKey key = new();

    public void Dispose()
    {
        key.Dispose();
        Directory.Delete(layer, recursive: true);
    }

    private string BuildDirectory => Path.Combine(layer, Framework);

    private string EntryPath => Path.Combine(BuildDirectory, Entry);

    private string SignedBuild(string floor, string builtAgainst)
    {
        Directory.CreateDirectory(BuildDirectory);
        var bytes = ManagedAssemblyBytes.Create("Fixture", ".NETCoreApp,Version=v11.0");
        File.WriteAllBytes(EntryPath, bytes);
        File.WriteAllText(
            Path.Combine(BuildDirectory, "Fixture.deps.json"),
            "{\"libraries\":{\"Reeve.PluginAbstractions/" + builtAgainst + "\":{\"type\":\"package\"}}}");
        var manifest =
            $"{{\"pluginTypeId\":\"p\",\"dllAssetName\":\"{Entry}\",\"builds\":[{{\"targetFramework\":\"{Framework}\","
            + $"\"sha256\":\"{MlDsaTestKey.Sha256Hex(EntryPath)}\",\"minSdkVersion\":\"{floor}\"}}]}}";
        return key.WithBuildSignatures(manifest, layer, Entry);
    }

    [Theory]
    [InlineData("1.3.0", "1.4.0")]
    [InlineData("2.0.0", "1.4.0")]
    [InlineData("1.9.0", "2.0.0")]
    public void An_install_of_a_verified_build_whose_floor_is_below_its_deps_file_is_refused(string floor, string builtAgainst)
    {
        var manifest = SignedBuild(floor, builtAgainst);

        var install = () => PluginBuildVerifier.Verify(manifest, layer, Entry, null, [key.Candidate()]);

        install.Should().Throw<PluginInstallFailedException>().Which.Reason.Should().Be("sdk_floor_below_build");
    }

    [Theory]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("1.5.0", "1.4.0")]
    public void An_install_of_a_verified_build_whose_floor_covers_its_deps_file_is_admitted(string floor, string builtAgainst)
    {
        var manifest = SignedBuild(floor, builtAgainst);

        var verified = PluginBuildVerifier.Verify(manifest, layer, Entry, null, [key.Candidate()]);

        verified.Signature.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void An_unsigned_build_is_left_to_the_floor_gates_even_when_its_floor_is_below_its_deps_file()
    {
        var manifest = SignedBuild("1.3.0", "1.4.0");

        var verified = PluginBuildVerifier.Verify(manifest, layer, Entry, null, []);

        verified.Signature.Status.Should().Be(SignatureStatus.Unsigned);
    }

    private static InstalledPluginFiles Loader() => new(
        NullLogger<InstalledPluginFiles>.Instance, Substitute.For<IServiceScopeFactory>(),
        Options.Create(new PluginsOptions()),
        hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
        trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>()));

    private bool Load(string manifest, string floor, out string? reason)
    {
        var parsed = Reeve.PluginPackaging.SemVer.TryParse(floor, out var floorVersion) ? floorVersion : default;
        var signature = Reeve.PluginPackaging.PluginBuildsReader.Read(manifest).Builds[0].Signature;
        var info = new InstalledPluginFiles.DllSigningInfo(
            Guid.NewGuid(), SignatureStatus.Verified, signature, null, [key.Candidate()])
        {
            ManifestJson = manifest,
            TargetFramework = Framework,
            SdkFloor = parsed,
        };
        return Loader().VerifyAssemblySignature(
            EntryPath, new Dictionary<string, InstalledPluginFiles.DllSigningInfo> { [Path.GetFullPath(EntryPath)] = info },
            installedOwnerTypeId: null, out reason);
    }

    [Fact]
    public void A_load_of_a_verified_build_whose_floor_is_below_its_deps_file_is_refused_with_the_floor_code()
    {
        var manifest = SignedBuild("1.3.0", "1.4.0");

        Load(manifest, "1.3.0", out var reason).Should().BeFalse();

        reason.Should().Be("sdk_floor_below_build");
    }

    [Fact]
    public void A_load_of_a_verified_build_whose_floor_covers_its_deps_file_is_admitted()
    {
        var manifest = SignedBuild("1.4.0", "1.4.0");

        Load(manifest, "1.4.0", out var reason).Should().BeTrue();

        reason.Should().BeNull();
    }

    [Fact]
    public void The_catalogue_reports_the_floor_code_and_not_signature_rejected_for_a_floor_below_the_build()
    {
        var manifest = new InstalledPluginManifest("p", Entry, layer);

        var floor = Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue.SignatureRefusal(manifest, "sdk_floor_below_build");
        var signature = Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue.SignatureRefusal(manifest, "signature_invalid");

        floor.Code.Should().Be("sdk_floor_below_build");
        signature.Code.Should().Be(Reeve.Infrastructure.Plugins.Catalogue.NativePluginRefusals.SignatureRejected);
    }
}
