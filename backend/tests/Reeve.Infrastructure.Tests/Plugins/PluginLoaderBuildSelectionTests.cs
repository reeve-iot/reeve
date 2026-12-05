using System.Reflection;
using System.Reflection.Emit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Plugins.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoaderBuildSelectionTests : IDisposable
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

    private static string Build(int framework, string floor) =>
        $$"""{"targetFramework":"net{{framework}}.0","sha256":"{{Hash}}","minBackendVersion":"{{floor}}"}""";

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

    private PluginLoader Loader(IHostRuntimeVersion? host = null, bool requireSignature = false)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new PluginLoader(
            NullLogger<PluginLoader>.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions { PluginsDirectory = _root, RequireSignature = requireSignature }),
            Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
            host ?? HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(services.GetRequiredService<IServiceScopeFactory>()));
    }

    private string[] BootReasons(PluginLoader loader, bool installed = true)
    {
        var ledger = new NativeBootLedger();
        loader.Load(new[] { _root }, ledger, installed
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [TypeId] = "1.0.0" }
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        return [.. ledger.Occurrences.Select(occurrence => occurrence.Reason)];
    }

    [Fact]
    public void Boot_and_hot_registration_load_the_build_the_runtime_selects_and_never_the_one_it_cannot_run()
    {
        var dir = Write(Manifest(Build(_runtime, "1.0.0"), Build(_runtime + 1, "1.0.0")), d =>
        {
            NotAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"));
            ManagedAssembly(Path.Combine(d, $"net{_runtime + 1}.0", "Reeve.Plugins.Future.dll"), _runtime + 1);
        });

        BootReasons(Loader()).Should().Contain("not_a_managed_assembly", "the build for this runtime is the one that was looked at");
        Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).DeclineReason
            .Should().Be("not_a_managed_assembly");
    }

    [Fact]
    public void A_build_beside_the_selected_one_is_never_opened()
    {
        var dir = Write(Manifest(Build(_runtime, "1.0.0"), Build(_runtime + 1, "1.0.0")), d =>
        {
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime);
            NotAssembly(Path.Combine(d, $"net{_runtime + 1}.0", "Reeve.Plugins.Future.dll"));
        });

        BootReasons(Loader()).Should().NotContain("not_a_managed_assembly");
        Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).DeclineReason
            .Should().NotBe("not_a_managed_assembly");
    }

    [Fact]
    public void A_release_none_of_whose_builds_the_runtime_can_run_is_not_loaded_and_names_the_runtime_it_needs()
    {
        var dir = Write(Manifest(Build(_runtime + 1, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime + 1}.0", "Reeve.Plugins.Future.dll"), _runtime + 1));

        BootReasons(Loader()).Should().Equal("target_framework_unsupported");
        Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).DeclineReason
            .Should().Be($"target_framework_unsupported: requires .NET {_runtime + 1}");
    }

    [Fact]
    public void A_release_whose_floors_the_host_misses_is_not_loaded_under_enforce()
    {
        var dir = Write(Manifest(Build(_runtime, "7.5.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));
        var host = new HostRuntimeVersion(_runtime, new SemVer(7, 0, 0));

        BootReasons(Loader(host)).Should().Equal("incompatible_host_version");
        Loader(host).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).DeclineReason
            .Should().StartWith("incompatible_host_version: requires backend >= 7.5.0");
    }

    [Fact]
    public void Under_warn_the_same_release_is_looked_at_instead_of_refused()
    {
        Write(Manifest(Build(_runtime, "7.5.0")), d =>
            NotAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll")));
        var host = new HostRuntimeVersion(_runtime, new SemVer(7, 0, 0), WarnOnFloor: true);

        BootReasons(Loader(host)).Should().Contain("not_a_managed_assembly").And.NotContain("incompatible_host_version");
    }

    [Fact]
    public void Under_RequireSignature_boot_refuses_an_installed_type_whose_signing_information_cannot_be_read()
    {
        Write(Manifest(Build(_runtime, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));

        BootReasons(Loader(requireSignature: true), installed: true).Should().Contain("signature_rejected");
    }

    [Fact]
    public void Hot_registration_under_RequireSignature_declines_when_the_installation_record_cannot_be_read()
    {
        var dir = Write(Manifest(Build(_runtime, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));

        var result = Loader(requireSignature: true).LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);

        result.DeclineReason.Should().Be("signing_info_unavailable");
        result.JudgesArtifact.Should().BeFalse("an unreadable record says nothing about the artifact");
    }

    [Fact]
    public void Hot_registration_without_RequireSignature_never_needs_the_installation_record()
    {
        var dir = Write(Manifest(Build(_runtime, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));

        Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).DeclineReason
            .Should().NotBe("signing_info_unavailable");
    }

    [Fact]
    public void A_dev_drop_with_no_installation_record_is_not_refused_for_missing_signing_information()
    {
        Write(Manifest(Build(_runtime, "1.0.0")), d =>
            ManagedAssembly(Path.Combine(d, $"net{_runtime}.0", "Reeve.Plugins.Future.dll"), _runtime));

        BootReasons(Loader(requireSignature: true), installed: false).Should().NotContain("signature_rejected");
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

        var result = Loader(requireSignature: requireSignature).VerifyAssemblySignature(
            dll, new Dictionary<string, PluginLoader.DllSigningInfo>(), installedOwner, out var rejected);

        result.Should().Be(allowed);
        rejected.Should().Be(reason);
    }

    [Theory]
    [InlineData(10, "sig-a")]
    [InlineData(11, "sig-b")]
    public void The_signing_information_of_a_listed_release_is_the_selected_builds_never_a_neighbours(int framework, string expected)
    {
        var release = $$"""
            {"dllAssetName":"P.dll","builds":[
             {"targetFramework":"net10.0","sha256":"{{Hash}}","signature":"sig-a"},
             {"targetFramework":"net11.0","sha256":"{{Hash}}","signature":"sig-b"}]}
            """;
        var selected = new PluginEntry.Resolved("/p/net.dll")
        {
            Build = PluginBuildsReader.Read(release).Builds.Single(build => build.FrameworkMajor == framework),
        };

        PluginLoader.SignatureOfSelectedBuild(release, selected).Should().Be(expected);
    }

    [Fact]
    public void A_release_that_does_not_declare_the_selected_build_gives_it_no_signature_so_it_verifies_as_unsigned()
    {
        var release = $$"""{"dllAssetName":"P.dll","builds":[{"targetFramework":"net10.0","sha256":"{{Hash}}","signature":"sig-a"}]}""";
        var selected = new PluginEntry.Resolved("/p/net11.dll")
        {
            Build = new PluginBuildDeclaration("net11.0", Hash, "from-disk", new CompatibilityRange(null, null)),
        };

        PluginLoader.SignatureOfSelectedBuild(release, selected).Should().BeNull();
    }

    [Fact]
    public void A_flat_releases_signature_is_its_own()
    {
        var release = $$"""{"dllAssetName":"P.dll","sha256":"{{Hash}}","signature":"flat-sig"}""";

        PluginLoader.SignatureOfSelectedBuild(release, new PluginEntry.Resolved("/p/P.dll")).Should().Be("flat-sig");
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
            [_root], TypeId, null, NullLogger.Instance, HostRuntimeVersion.Current, null);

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
