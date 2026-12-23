using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginExecutableBuildVerifierTests : IDisposable
{
    private const string OwnFile = $"{NativePackage.X64}/{NativePackage.Executable}";
    private const string OtherFile = $"{NativePackage.Arm64}/{NativePackage.Executable}";

    private readonly string layer = Directory.CreateTempSubdirectory("reeve-executable-").FullName;
    private readonly MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);

    public void Dispose()
    {
        key.Dispose();
        Directory.Delete(layer, recursive: true);
    }

    private IReadOnlyList<SigningKeyCandidate> Keys => [new(Convert.ToBase64String(key.ExportMLDsaPublicKey()), null, false)];

    private VerifiedBuilds Verify(NativePackage package, string manifest)
    {
        package.WriteTo(layer);
        return PluginBuildVerifier.Verify(manifest, layer, NativePackage.Executable, null, Keys);
    }

    private PluginInstallFailedException Refusal(NativePackage package)
    {
        var manifest = package.Manifest(key);
        return this.Invoking(test => test.Verify(package, manifest)).Should().Throw<PluginInstallFailedException>().Which;
    }

    [Fact]
    public void A_signed_package_is_admitted_with_the_build_of_every_platform_verified()
    {
        var package = new NativePackage().Built();

        var verified = Verify(package, package.Manifest(key));

        verified.IsList.Should().BeTrue();
        verified.Builds.Select(build => build.EntryPath).Should().BeEquivalentTo(
            [Path.Combine(layer, OwnFile), Path.Combine(layer, OtherFile)]);
        verified.Signature.Status.Should().Be(SignatureStatus.Verified);
    }

    [Fact]
    public void An_unsigned_package_is_admitted_as_unsigned()
    {
        var package = new NativePackage().Built();

        Verify(package, package.Manifest()).Signature.Status.Should().Be(SignatureStatus.Unsigned);
    }

    [Fact]
    public void A_file_beside_the_executable_that_changed_after_signing_breaks_the_signature()
    {
        var package = new NativePackage().Built().With($"{NativePackage.X64}/lib/helper.so", [1]);
        var manifest = package.Manifest(key);

        var act = () => Verify(package.With($"{NativePackage.X64}/lib/helper.so", [2]), manifest);

        act.Should().Throw<PluginInstallFailedException>();
    }

    public static TheoryData<byte[], string> FilesThatDoNotRun => new()
    {
        { "MZ and the rest of an assembly"u8.ToArray(), "not an ELF program" },
        { NativePackage.Elf(NativePackage.X64), "another architecture" },
    };

    [Theory]
    [MemberData(nameof(FilesThatDoNotRun))]
    public void Every_build_is_checked_for_an_executable_of_its_platform(byte[] content, string reason)
    {
        var refusal = Refusal(new NativePackage().Built().With(OtherFile, content));

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativePackage.Arm64).And.Contain(reason);
    }

    [Fact]
    public void A_build_that_brings_its_own_copy_of_the_library_of_the_host_is_refused()
    {
        var refusal = Refusal(new NativePackage().Built().With($"{NativePackage.X64}/{NativeBuildCheck.HostLibrary}", [1]));

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativeBuildCheck.HostLibrary);
    }

    [Fact]
    public void A_build_without_the_file_the_pool_starts_it_by_is_refused_naming_it()
    {
        var refusal = Refusal(new NativePackage().Built().Without($"{NativePackage.Arm64}/{NativePluginFile.FileName}"));

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativePluginFile.FileName).And.Contain(NativePackage.Arm64);
    }

    public static TheoryData<byte[], string> FilesOfAnotherPlugin => new()
    {
        { NativePackage.PluginFile("other-type", "1.0.0", NativePackage.Executable), "pluginTypeId" },
        { NativePackage.PluginFile(NativePackage.TypeId, "1.0.1", NativePackage.Executable), "version" },
        { NativePackage.PluginFile(NativePackage.TypeId, "1.0.0", "unchecked"), "executable" },
        { NativePackage.PluginFile(NativePackage.TypeId, "1.0.0", NativePackage.Executable, "Other name"), "declared" },
    };

    [Theory]
    [MemberData(nameof(FilesOfAnotherPlugin))]
    public void A_build_whose_file_for_the_pool_differs_from_the_manifest_is_refused_naming_the_difference(byte[] file, string difference)
    {
        var refusal = Refusal(new NativePackage().Built()
            .With($"{NativePackage.Arm64}/unchecked", "#!/bin/sh"u8.ToArray())
            .With($"{NativePackage.Arm64}/{NativePluginFile.FileName}", file));

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativePackage.Arm64).And.Contain(NativePluginFile.FileName).And.Contain($"at {difference}");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schemaVersion":1,"pluginTypeId":"acme-switch","version":"1.0.0","executable":"acme-switch"}""")]
    public void A_build_whose_file_for_the_pool_cannot_be_read_is_refused_naming_it(string content)
    {
        var refusal = Refusal(new NativePackage().Built()
            .With($"{NativePackage.Arm64}/{NativePluginFile.FileName}", Encoding.UTF8.GetBytes(content)));

        refusal.Reason.Should().Be("invalid_build");
        refusal.Message.Should().Contain(NativePluginFile.FileName).And.Contain(NativePackage.Arm64);
    }

    [Fact]
    public void An_executable_that_differs_from_the_hash_in_the_manifest_is_refused()
    {
        var package = new NativePackage().Built();
        var manifest = package.Manifest(key);

        var act = () => Verify(package.With(OtherFile, NativePackage.Elf(NativePackage.Arm64, marker: 7)), manifest);

        act.Should().Throw<PluginInstallFailedException>().Which.Message.Should().Contain("sha256");
    }

    [Fact]
    public void An_installed_package_keeps_its_verified_signature_on_revalidation()
    {
        var package = new NativePackage().Built();
        package.WriteTo(layer);

        var result = PluginBuildVerifier.Revalidate(package.Manifest(key), layer, NativePackage.Executable, null, Keys);

        result.Status.Should().Be(SignatureStatus.Verified);
    }
}
