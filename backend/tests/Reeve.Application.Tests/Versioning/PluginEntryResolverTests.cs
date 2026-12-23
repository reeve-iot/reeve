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
            var json = $$"""{"dllAssetName":"{{Path.GetFileName(path)}}","sha256":"digest","signature":"sig","minSdkVersion":"1.0.0"}""";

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
            var json = $$"""{"dllAssetName":"{{Path.GetFileName(path)}}","sha256":"digest","signature":"sig","minSdkVersion":"1.0.0"}""";

            var result = PluginEntryResolver.Resolve(json, Path.GetDirectoryName(path)!, new HostRuntimeVersion(runtimeMajor));

            result.Entry.Should().BeOfType<PluginEntry.Resolved>().Which.EntryPath.Should().Be(path);
            result.Release.Should().Be(new PluginReleaseFacts("digest", "sig", new CompatibilityRange(null, null))
            {
                SdkFloor = new SemVer(1, 0, 0),
            });
        }
        finally { File.Delete(path); }
    }

    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static readonly string Sig10 = Convert.ToBase64String(Enumerable.Repeat((byte)10, 3309).ToArray());

    private static readonly string Sig11 = Convert.ToBase64String(Enumerable.Repeat((byte)11, 3309).ToArray());

    private static string FloorAboveHost => $"{LoadedSdkVersion.Current.Major}.{LoadedSdkVersion.Current.Minor + 1}.0";

    private static string TwoBuilds(string floor10 = "1.0.0", string floor11 = "1.0.0") =>
        "{\"dllAssetName\":\"Plugin.dll\",\"builds\":["
        + "{\"targetFramework\":\"net10.0\",\"sha256\":\"" + Hash + "\",\"signature\":\"" + Sig10 + "\",\"minSdkVersion\":\"" + floor10 + "\"},"
        + "{\"targetFramework\":\"net11.0\",\"sha256\":\"" + Hash + "\",\"signature\":\"" + Sig11 + "\",\"minSdkVersion\":\"" + floor11 + "\"}]}";

    [Fact]
    public void A_list_manifest_with_a_malformed_build_is_refused_as_invalid_while_the_release_facts_survive()
    {
        var json = """{"dllAssetName":"Plugin.dll","builds":[{"targetFramework":"net10.0","sha256":"x","signature":"sig","minSdkVersion":"1.0.0"}]}""";

        var result = PluginEntryResolver.ResolveManifest(json, HostRuntimeVersion.Current);

        result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
    }

    [Theory]
    [InlineData(10, false, "net10.0", 10)]
    [InlineData(11, false, "net11.0", 11)]
    [InlineData(11, true, "net10.0", 10)]
    public void A_list_manifest_resolves_to_the_selected_builds_entry_and_carries_that_builds_signature(
        int runtimeMajor, bool newerBuildFloorAboveHost, string framework, int signedAs)
    {
        var signature = signedAs == 10 ? Sig10 : Sig11;
        var host = new HostRuntimeVersion(runtimeMajor);

        var entry = PluginEntryResolver.ResolveManifest(
            TwoBuilds(floor11: newerBuildFloorAboveHost ? FloorAboveHost : "1.0.0"), host, "/plugins/repo/1.0.0").Entry;

        var resolved = entry.Should().BeOfType<PluginEntry.Resolved>().Subject;
        resolved.EntryPath.Should().Be(Path.Combine("/plugins/repo/1.0.0", framework, "Plugin.dll"));
        resolved.Build!.Signature.Should().Be(signature);
    }

    [Fact]
    public void A_list_manifest_no_build_of_which_the_runtime_can_run_is_refused_naming_the_runtime_it_needs()
    {
        var json = TwoBuilds().Replace("net10.0", "net12.0");

        var entry = PluginEntryResolver.ResolveManifest(json, new HostRuntimeVersion(10)).Entry;

        entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, 11));
    }

    [Fact]
    public void A_list_manifest_whose_floors_the_host_misses_is_refused_with_a_message_naming_the_floor()
    {
        var entry = PluginEntryResolver.ResolveManifest(TwoBuilds(FloorAboveHost, FloorAboveHost), new HostRuntimeVersion(10)).Entry;

        var refused = entry.Should().BeOfType<PluginEntry.Refused>().Subject;
        refused.Reason.Should().Be("sdk_too_old");
        refused.Describe().Should().Contain(FloorAboveHost);
        refused.UpgradeHostCures.Should().BeTrue();
    }

    [Fact]
    public void Under_warn_the_unmet_floor_travels_with_the_loaded_build_so_the_load_can_be_audited()
    {
        var entry = PluginEntryResolver.ResolveManifest(
            TwoBuilds(FloorAboveHost, FloorAboveHost), new HostRuntimeVersion(10, WarnOnFloor: true)).Entry;

        entry.Should().BeOfType<PluginEntry.Resolved>().Which.UnmetFloor.Should().Be(new SemVer(LoadedSdkVersion.Current.Major, LoadedSdkVersion.Current.Minor + 1, 0));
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
            var result = PluginEntryResolver.Resolve(TwoBuilds(), directory, new HostRuntimeVersion(10));

            result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.TargetFrameworkUnsupported, runtimeMajor + 1));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void A_manifest_without_a_dll_asset_is_refused_as_invalid_whatever_else_it_carries()
    {
        var json = """{"sha256":"digest","signature":"sig"}""";

        var result = PluginEntryResolver.Resolve(json, Path.GetTempPath(), HostRuntimeVersion.Current);

        result.Entry.Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be("invalid_manifest");
        result.Release.Should().Be(new PluginReleaseFacts("digest", "sig", new CompatibilityRange(null, null)));
    }

    [Fact]
    public void A_flat_native_manifest_is_refused_at_load_for_a_missing_floor_or_another_major_and_resolved_with_the_unmet_floor_under_warn()
    {
        var sdk = LoadedSdkVersion.Current;
        string Flat(string? floor) =>
            $$"""{"dllAssetName":"P.dll"{{(floor is null ? "" : $",\"minSdkVersion\":\"{floor}\"")}}}""";
        var tooNew = $"{sdk.Major}.{sdk.Minor + 1}.0";

        PluginEntryResolver.ResolveManifest(Flat(null), HostRuntimeVersion.Current).Entry
            .Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be("sdk_floor_missing");
        PluginEntryResolver.ResolveManifest(Flat($"{sdk.Major + 1}.0.0"), HostRuntimeVersion.Current).Entry
            .Should().BeOfType<PluginEntry.Refused>().Which.Reason.Should().Be("sdk_major_mismatch");
        PluginEntryResolver.ResolveManifest(Flat(tooNew), new HostRuntimeVersion(10, WarnOnFloor: true)).Entry
            .Should().BeOfType<PluginEntry.Resolved>().Which.UnmetFloor.Should().Be(new SemVer(sdk.Major, sdk.Minor + 1, 0));
    }

    [Fact]
    public void A_native_manifest_naming_no_entry_is_refused_as_invalid_with_no_empty_path()
    {
        var result = PluginEntryResolver.Resolve("""{"sha256":"digest","minSdkVersion":"1.0.0"}""",
            Path.GetTempPath(), HostRuntimeVersion.Current);

        result.Entry.Should().Be(new PluginEntry.Refused(PluginEntryRefusal.InvalidManifest));
        result.Release.SdkFloor.Should().Be(new SemVer(1, 0, 0));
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

    private static HostRuntimeVersion HostOn(string runtimeIdentifier) =>
        new(HostRuntimeVersion.Current.Major) { RuntimeIdentifier = runtimeIdentifier };

    private static string ExecutableFor(params string[] runtimeIdentifiers) =>
        "{\"executable\":\"acme-switch\",\"builds\":["
        + string.Join(',', runtimeIdentifiers.Select(runtimeIdentifier =>
            $$"""{"runtimeIdentifier":"{{runtimeIdentifier}}","sha256":"{{Hash}}","minSdkVersion":"1.0.0"}"""))
        + "]}";

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    public void An_executable_resolves_to_the_build_of_the_platform_the_host_runs_on(string runtimeIdentifier)
    {
        var entry = PluginEntryResolver.ResolveManifest(ExecutableFor("linux-x64", "linux-arm64"), HostOn(runtimeIdentifier)).Entry;

        entry.Should().BeOfType<PluginEntry.Resolved>().Which.EntryPath.Should().Be(Path.Combine(runtimeIdentifier, "acme-switch"));
    }

    [Fact]
    public void An_executable_without_a_build_for_the_host_is_refused_naming_its_platforms_and_the_one_of_the_host()
    {
        var entry = PluginEntryResolver.ResolveManifest(ExecutableFor("linux-arm64"), HostOn("linux-x64")).Entry;

        var refused = entry.Should().BeOfType<PluginEntry.Refused>().Subject;
        refused.Reason.Should().Be("runtime_identifier_unsupported");
        refused.UpgradeHostCures.Should().BeFalse("no upgrade changes the processor of the host");
        refused.Describe().Should().Contain("linux-arm64").And.Contain("linux-x64");
    }
}
