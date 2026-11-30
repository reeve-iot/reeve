using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Workloads;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeBootRecordTests : IDisposable
{
    private const string TypeId = "throwing-part";
    private const string MatcherTypeId = "discovery-matcher-fixture";
    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-666666666666");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-throwing-part-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void A_reinstall_of_the_booted_version_has_nothing_pending_when_a_part_threw_while_boot_built_it()
    {
        var dir = Stage("PluginWithThrowingPart", TypeId);
        var ledger = new NativeBootLedger();
        Loader().Load([_root], ledger);

        var load = Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);

        ledger.Occurrences.Should().Contain(o => o.PluginTypeId == TypeId && o.Reason.StartsWith("plugin code threw"));
        load.BootOnlyParts.Should().Be(BootOnlyPartKinds.Triggers | BootOnlyPartKinds.AlertSubscribers);
        BootOnlyPartsFunction.Decide(load.BootOnlyParts, ledger.BootOnlyPartsOf(TypeId), version: null)
            .Should().Be(new BootOnlyPartsVerdict(false, BootOnlyPartKinds.None));
    }

    [Fact]
    public void Boot_indexes_discovery_matchers_without_recording_a_boot_only_kind()
    {
        var dir = Stage("PluginWithDiscoveryMatcher", MatcherTypeId);
        var ledger = new NativeBootLedger();
        var booted = Loader().Load([_root], ledger);

        var load = Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);

        booted.MatcherIndex.HasMatchersFor(MatcherTypeId).Should().BeTrue();
        ledger.BootOnlyPartsOf(MatcherTypeId).Should().BeNull();
        BootOnlyPartsFunction.Decide(load.BootOnlyParts, ledger.BootOnlyPartsOf(MatcherTypeId), "2.0.0")
            .Should().Be(new BootOnlyPartsVerdict(false, BootOnlyPartKinds.None));
    }

    private static PluginLoader Loader() =>
        new(NullLogger<PluginLoader>.Instance,
            EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysSource: new DatabaseTrustedKeysSource(EmptyInstallRecords.Scopes()));

    private string Stage(string fixture, string typeId)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config,
            TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(built).Should().BeTrue("the fixture must be built before this suite runs");
        var dir = Path.Combine(_root, RepositoryId.ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        foreach (var dll in Directory.GetFiles(built, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{typeId}}",
              "version": "1.0.0",
              "displayName": "{{fixture}}",
              "loader": "native",
              "dllAssetName": "{{fixture}}.dll"
            }
            """);
        return dir;
    }
}
