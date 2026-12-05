using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Workloads;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativePartialTypeLoadTests : IDisposable
{
    private const string TypeId = "partial-type-load";
    private const string Version = "2.0.0";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-partial-type-load-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static string FixtureOutputDir(string fixture)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
    }

    private string CopyFixtureTo(string fixture, string directoryVersion)
    {
        var built = FixtureOutputDir(fixture);
        Directory.Exists(built).Should().BeTrue($"the fixture '{fixture}' must be built before this suite runs");
        var dir = Path.Combine(_root, RepositoryId.ToString("D"), directoryVersion);
        Directory.CreateDirectory(dir);
        foreach (var dll in Directory.GetFiles(built, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        return dir;
    }

    private static PluginLoader Loader(ILogger<PluginLoader>? logger = null) =>
        new(logger ?? NullLogger<PluginLoader>.Instance,
            EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(EmptyInstallRecords.Scopes()));

    private string Stage(string version = Version)
    {
        var dir = CopyFixtureTo("PluginWithPartialTypeLoad", version);
        var missing = Path.Combine(dir, "PluginWithPartialTypeLoad.Missing.dll");
        if (File.Exists(missing))
            File.Delete(missing);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{TypeId}}",
              "version": "{{version}}",
              "displayName": "Partial Type Load",
              "loader": "native",
              "dllAssetName": "PluginWithPartialTypeLoad.dll"
            }
            """);
        Reeve.Tests.Shared.DeclaredManifests.Declare(Path.Combine(dir, InstalledPluginManifest.FileName));
        return dir;
    }

    private static PluginLoader.NativeFactoryLoadResult HotLoad(PluginLoader loader, string dir) =>
        loader.LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);

    [Fact]
    public void The_census_of_a_partial_type_load_names_no_boot_only_kind_because_its_parts_run_in_the_pool()
    {
        var dir = Stage();

        var load = HotLoad(Loader(), dir);

        load.Factory.Should().NotBeNull();
        load.BootOnlyParts.Should().Be(BootOnlyPartKinds.None);
        load.PooledOwner!.Declared.Parts.AlertSubscribers.Should().NotBeEmpty();
    }

    [Fact]
    public void A_hot_load_logs_a_partial_type_load_once()
    {
        var log = new RecordingLogger<PluginLoader>();
        var dir = Stage();

        HotLoad(Loader(log), dir);

        log.Entries.Should().ContainSingle(e => e.Message.Contains("Partial type-load"));
    }

    [Fact]
    public void A_boot_logs_a_partial_type_load_once_and_no_plugin_code_fault()
    {
        var log = new RecordingLogger<PluginLoader>();
        Stage();

        Loader(log).Load(new[] { _root }, new NativeBootLedger());

        log.Entries.Should().ContainSingle(e => e.Message.Contains("Partial type-load"));
        log.Entries.Should().NotContain(e => e.Message.Contains("threw while it was loaded"));
    }

    [Fact]
    public void A_hot_load_of_a_partial_type_load_says_why_and_still_yields_the_factory()
    {
        var dir = Stage();

        var load = HotLoad(Loader(), dir);

        load.Factory.Should().NotBeNull();
        load.PartialLoad.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void An_install_logs_a_partial_type_load_once_across_its_gate_and_its_loads()
    {
        var log = new RecordingLogger<PluginLoader>();
        var dir = Stage();

        var loader = Loader(log);
        loader.InspectNativeRegistration(Path.Combine(dir, "PluginWithPartialTypeLoad.dll"));
        var first = HotLoad(loader, dir);
        var second = HotLoad(Loader(log), dir);

        log.Entries.Should().ContainSingle(e => e.Message.Contains("Partial type-load"));
        first.PartialLoad.Should().NotBeNullOrEmpty();
        second.PartialLoad.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void A_partial_type_load_at_another_path_is_logged_again()
    {
        var log = new RecordingLogger<PluginLoader>();
        var first = Stage();
        var second = Stage("2.0.1");

        HotLoad(Loader(log), first);
        HotLoad(Loader(log), second);

        log.Entries.Where(e => e.Message.Contains("Partial type-load")).Should().HaveCount(2);
    }
}
