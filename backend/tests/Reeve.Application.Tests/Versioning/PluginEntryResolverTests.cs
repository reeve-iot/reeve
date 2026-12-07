using System.Reflection;
using System.Reflection.Emit;
using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public sealed class PluginEntryResolverTests
{
    [Fact]
    public void Reads_target_framework_from_metadata_without_loading_assembly()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var path = CreateAssembly($".NETCoreApp,Version=v{runtimeMajor + 1}.0");
        try
        {
            var result = PluginTargetFrameworkReader.Read(path);
            result.Should().Be(new Version(runtimeMajor + 1, 0));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Refuses_flat_manifest_when_runtime_is_older_than_entry_framework()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var path = CreateAssembly($".NETCoreApp,Version=v{runtimeMajor + 1}.0");
        try
        {
            var json = $$"""{"dllAssetName":"{{Path.GetFileName(path)}}","sha256":"digest","signature":"sig","minBackendVersion":"1.0.0"}""";

            var result = PluginEntryResolver.Resolve(json, Path.GetDirectoryName(path)!, new HostRuntimeVersion(runtimeMajor));

            result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, runtimeMajor + 1));
            result.Release.Signature.Should().Be("sig", "a refused entry still carries the release facts");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Resolves_flat_manifest_matching_the_runtime()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var path = CreateAssembly($".NETCoreApp,Version=v{runtimeMajor}.0");
        try
        {
            var json = $$"""{"dllAssetName":"{{Path.GetFileName(path)}}","sha256":"digest","signature":"sig","minBackendVersion":"1.0.0"}""";

            var result = PluginEntryResolver.Resolve(json, Path.GetDirectoryName(path)!, new HostRuntimeVersion(runtimeMajor));

            result.Entry.Should().BeOfType<PluginEntry.Resolved>().Which.EntryPath.Should().Be(path);
            result.Release.Should().Be(new PluginReleaseFacts("digest", "sig", new CompatibilityRange(new SemVer(1, 0, 0), null)));
        }
        finally { File.Delete(path); }
    }

    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string TwoBuilds(string floor10 = "7.5.0", string floor11 = "8.0.0") =>
        "{\"dllAssetName\":\"Plugin.dll\",\"builds\":["
        + "{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\",\"signature\":\"sig10\",\"minBackendVersion\":\"" + floor10 + "\"},"
        + "{\"targetFramework\":\"net11.0\",\"sha256\":\"" + Hash + "\",\"signature\":\"sig11\",\"minBackendVersion\":\"" + floor11 + "\"}]}";

    [Fact]
    public void A_list_manifest_with_a_malformed_build_is_refused_as_invalid_while_the_release_facts_survive()
    {
        var json = """{"dllAssetName":"Plugin.dll","builds":[{"targetFramework":"net10.0","sha256":"x","signature":"sig","minBackendVersion":"1.0.0"}]}""";

        var result = PluginEntryResolver.ResolveManifest(json, HostRuntimeVersion.Current);

        result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
    }

    [Theory]
    [InlineData(10, "9.0.0", "net10.0", "sig10")]
    [InlineData(11, "8.0.0", "net11.0", "sig11")]
    [InlineData(11, "7.9.0", "net10.0", "sig10")]
    public void A_list_manifest_resolves_to_the_selected_builds_entry_and_carries_that_builds_signature(
        int runtimeMajor, string hostVersion, string framework, string signature)
    {
        var host = new HostRuntimeVersion(runtimeMajor, SemVer.TryParse(hostVersion, out var v) ? v : null);

        var entry = PluginEntryResolver.ResolveManifest(TwoBuilds(), host, "/plugins/repo/1.0.0").Entry;

        var resolved = entry.Should().BeOfType<PluginEntry.Resolved>().Subject;
        resolved.EntryPath.Should().Be(Path.Combine("/plugins/repo/1.0.0", framework, "Plugin.dll"));
        resolved.Build!.Signature.Should().Be(signature);
    }

    [Fact]
    public void A_list_manifest_no_build_of_which_the_runtime_can_run_is_refused_naming_the_runtime_it_needs()
    {
        var json = TwoBuilds().Replace("net10.0", "net12.0");

        var entry = PluginEntryResolver.ResolveManifest(json, new HostRuntimeVersion(10, new SemVer(9, 0, 0))).Entry;

        entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, 11));
    }

    [Fact]
    public void A_list_manifest_whose_floors_the_host_misses_is_refused_with_a_message_naming_the_floor()
    {
        var entry = PluginEntryResolver.ResolveManifest(TwoBuilds("7.5.0", "8.0.0"), new HostRuntimeVersion(10, new SemVer(7, 0, 0))).Entry;

        var refused = entry.Should().BeOfType<PluginEntry.Refused>().Subject;
        refused.Reason.Should().Be("incompatible_host_version");
        refused.Describe().Should().Contain("7.5.0");
        refused.UpgradeHostCures.Should().BeTrue();
    }

    [Fact]
    public void Under_warn_the_unmet_floor_travels_with_the_loaded_build_so_the_load_can_be_audited()
    {
        var entry = PluginEntryResolver.ResolveManifest(
            TwoBuilds("7.5.0", "8.0.0"), new HostRuntimeVersion(10, new SemVer(7, 0, 0), WarnOnFloor: true)).Entry;

        entry.Should().BeOfType<PluginEntry.Resolved>().Which.UnmetFloor.Should().Be(new SemVer(7, 5, 0));
    }

    [Fact]
    public void A_selected_listed_build_whose_dll_targets_a_newer_runtime_than_the_host_is_still_refused()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "net10.0"));
        File.Move(CreateAssembly($".NETCoreApp,Version=v{runtimeMajor + 1}.0"), Path.Combine(directory, "net10.0", "Plugin.dll"));
        try
        {
            var result = PluginEntryResolver.Resolve(TwoBuilds(), directory, new HostRuntimeVersion(10, new SemVer(9, 0, 0)));

            result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, runtimeMajor + 1));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void A_wasm_manifest_has_no_native_entry_and_is_never_refused_for_it()
    {
        var json = """{"loader":"wasm","moduleAssetName":"m.wasm","sha256":"digest","signature":"sig","compatibility":{"minAppVersion":"2.0.0","maxAppVersion":"3.0.0"}}""";

        var result = PluginEntryResolver.Resolve(json, Path.GetTempPath(), HostRuntimeVersion.Current);

        result.Entry.Should().Be(new PluginEntry.NotNative());
        result.Release.Should().Be(new PluginReleaseFacts(
            "digest", "sig", new CompatibilityRange(new SemVer(2, 0, 0), new SemVer(3, 0, 0))));
    }

    [Fact]
    public void A_native_manifest_naming_no_entry_is_refused_as_invalid_with_no_empty_path()
    {
        var result = PluginEntryResolver.Resolve("""{"sha256":"digest","minBackendVersion":"1.0.0"}""",
            Path.GetTempPath(), HostRuntimeVersion.Current);

        result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
        result.Release.Compatibility.MinInclusive.Should().Be(new SemVer(1, 0, 0));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    public void Release_facts_of_unreadable_input_are_unconstrained_and_never_throw(string? json)
    {
        var facts = PluginEntryResolver.ReadRelease(json);

        facts.Should().Be(new PluginReleaseFacts(null, null, new CompatibilityRange(null, null)));
        PluginEntryResolver.ResolveManifest(json, HostRuntimeVersion.Current).Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
    }

    private static string CreateAssembly(string targetFramework)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");
        var builder = new PersistedAssemblyBuilder(new AssemblyName("PluginFixture"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [targetFramework]));
        builder.DefineDynamicModule("main");
        using (var stream = File.Create(path))
            builder.Save(stream);
        return path;
    }
}
