using System.Reflection;
using System.Reflection.Emit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginPackaging;
using Reeve.Plugins.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginFilesBuildSelectionTests : IDisposable
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string TypeId = "future";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-build-selection-" + Guid.NewGuid().ToString("N"));
    private readonly int _runtime = HostRuntimeVersion.Current.Major;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Install => Path.Combine(_root, Guid.NewGuid().ToString("D"), "1.0.0");

    private static void ManagedAssembly(string path, int framework)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Reeve.Plugins.Future"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{framework}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = File.Create(path);
        builder.Save(stream);
    }

    private static void NotAssembly(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a managed assembly");
    }

    private static string Opaque(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 3309).ToArray());

    private static readonly string SigA = Opaque(1);

    private static readonly string SigB = Opaque(2);

    private static readonly string SigFlat = Opaque(3);

    private static string Build(int framework, string floor) =>
        $$"""{"targetFramework":"net{{framework}}.0","sha256":"{{Hash}}","minSdkVersion":"{{floor}}"}""";

    private static string Manifest(params string[] builds) =>
        $$"""{"pluginTypeId":"{{TypeId}}","version":"1.0.0","dllAssetName":"Reeve.Plugins.Future.dll","builds":[{{string.Join(",", builds)}}]}""";

    private string Write(string manifest, Action<string> files)
    {
        var dir = Install;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), manifest);
        files(dir);
        Reeve.Tests.Shared.DeclaredManifests.DeclareEmpty(Path.Combine(dir, InstalledPluginManifest.FileName));
        return dir;
    }

    private InstalledPluginFiles Loader(bool requireSignature = false)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new InstalledPluginFiles(
            NullLogger<InstalledPluginFiles>.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions { PluginsDirectory = _root, RequireSignature = requireSignature }),
            HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>()));
    }

    [Theory]
    [InlineData(true, TypeId, false, "signing_info_missing")]
    [InlineData(true, null, true, null)]
    [InlineData(false, TypeId, true, null)]
    [InlineData(false, null, true, null)]
    public void Only_a_selected_dll_of_an_installed_type_can_be_refused_for_having_no_signing_entry(
        bool requireSignature, string? installedOwner, bool allowed, string? reason)
    {
        var dll = Path.Combine(_root, "x", "Reeve.Plugins.Future.dll");
        NotAssembly(dll);

        var result = Loader(requireSignature).VerifyAssemblySignature(
            dll, new Dictionary<string, InstalledPluginFiles.DllSigningInfo>(), installedOwner, out var rejected);

        result.Should().Be(allowed);
        rejected.Should().Be(reason);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void The_signing_information_of_a_listed_release_is_the_selected_builds_never_a_neighbours(int framework)
    {
        var expected = framework == 10 ? SigA : SigB;
        var release = $$"""
            {"dllAssetName":"P.dll","builds":[
             {"targetFramework":"net10.0","sha256":"{{Hash}}","minSdkVersion":"1.0.0","signature":"{{SigA}}"},
             {"targetFramework":"net11.0","sha256":"{{Hash}}","minSdkVersion":"1.0.0","signature":"{{SigB}}"}]}
            """;
        var selected = new PluginEntry.Resolved("/p/net.dll")
        {
            Build = PluginBuildsReader.Read(release).Builds.Single(build => build.FrameworkMajor == framework),
        };

        InstalledPluginFiles.SignatureOfSelectedBuild(release, selected).Should().Be(expected);
    }

    [Fact]
    public void A_release_that_does_not_declare_the_selected_build_gives_it_no_signature_so_it_verifies_as_unsigned()
    {
        var release = $$"""{"dllAssetName":"P.dll","builds":[{"targetFramework":"net10.0","sha256":"{{Hash}}","minSdkVersion":"1.0.0","signature":"{{SigA}}"}]}""";
        var selected = new PluginEntry.Resolved("/p/net11.dll")
        {
            Build = new PluginBuildDeclaration("net11.0", Hash, "from-disk", null),
        };

        InstalledPluginFiles.SignatureOfSelectedBuild(release, selected).Should().BeNull();
    }

    [Fact]
    public void A_flat_releases_signature_is_its_own()
    {
        var release = $$"""{"dllAssetName":"P.dll","sha256":"{{Hash}}","minSdkVersion":"1.0.0","signature":"{{SigFlat}}"}""";

        InstalledPluginFiles.SignatureOfSelectedBuild(release, new PluginEntry.Resolved("/p/P.dll")).Should().Be(SigFlat);
    }

    [Fact]
    public void A_dll_under_a_manifest_directory_is_a_convention_plugin_for_nobody()
    {
        var dir = Write(Manifest(Build(_runtime, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));
        var stray = Path.Combine(_root, "dropped", "Reeve.Plugins.Dev.dll");
        ManagedAssembly(stray, _runtime);
        var owners = InstalledPluginManifest.ScanInstallRoot(_root).Select(m => m.DirectoryPath).ToArray();

        var found = InstalledPluginManifest.FindConventionAssemblies(_root, owners, null);

        found.Should().Equal(stray);
        found.Should().NotContain(file => file.StartsWith(dir, StringComparison.Ordinal));
    }

    [Fact]
    public void The_reload_fallback_does_not_offer_a_dll_under_a_manifest_directory()
    {
        Write(Manifest(Build(_runtime, "1.0.0")).Replace($"\"{TypeId}\"", "\"owner-of-the-directory\""), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));

        var resolved = PluginInstanceManager.ResolveInstalledAssemblyPath(
            [_root], TypeId, null, NullLogger.Instance, HostRuntimeVersion.Current);

        resolved.Should().BeOfType<PluginInstalledAssemblyResolution.Missing>();
    }

    [Fact]
    public void A_separate_install_root_is_not_walked_for_convention_dlls_and_a_development_directory_still_is()
    {
        var install = Path.Combine(_root, "install");
        var development = Path.Combine(_root, "development");
        ManagedAssembly(Path.Combine(install, "Reeve.Plugins.Hand.dll"), _runtime);
        ManagedAssembly(Path.Combine(development, "Reeve.Plugins.Dev.dll"), _runtime);

        InstalledPluginManifest.FindConventionAssemblies(_root, [], install).Select(Path.GetFileName)
            .Should().Equal("Reeve.Plugins.Dev.dll");
        InstalledPluginManifest.FindConventionAssemblies(_root, [], null).Select(Path.GetFileName)
            .Should().BeEquivalentTo("Reeve.Plugins.Dev.dll", "Reeve.Plugins.Hand.dll");
    }
}
