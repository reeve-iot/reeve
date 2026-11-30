using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ReeveWorkloadModuleManifestSourceTests : IDisposable
{
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "zwave-adapter";

    private readonly string root = Path.Combine(Path.GetTempPath(), "reeve-manifest-src-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task The_highest_declaration_on_disk_is_the_candidate()
    {
        WriteVersionDir("1.0.0", marker: false);
        WriteVersionDir("2.0.0", marker: true);

        var read = await Source().GetAvailableAsync(ModuleId);

        HasMarker(read.HighestAvailable).Should().BeTrue("2.0.0 is on disk and is the higher declaration");
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_on_disk_declaration_sets_the_refusal_bit_and_offers_no_candidate()
    {
        WriteRefusedVersionDir("1.0.0");

        var read = await Source(WithBundledFactory()).GetAvailableAsync(ModuleId);

        read.Refused.Should().BeTrue();
        read.HighestAvailable.Should().BeNull("a refused declaration is not a candidate");
        read.Bundled.Should().NotBeNull(
            "the factory's declaration is still REPORTED — whether it may be served on a refusal is the library's call");
    }

    [Fact]
    public async Task A_code_only_module_reports_its_factory_declaration_and_no_candidate()
    {

        var read = await Source(WithBundledFactory()).GetAvailableAsync(ModuleId);

        read.Bundled.Should().NotBeNull();
        read.Bundled!.Workloads.Should().ContainSingle().Which.Id.Should().Be(WorkloadId);
        read.HighestAvailable.Should().BeNull();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task An_invalid_factory_declaration_throws_rather_than_reading_as_none()
    {
        var registry = Registry(new BundledFactory(ModuleId, """{"schemaVersion":1,"workloads":[{"id":""}]}"""));

        await FluentActions.Awaiting(() => Source(registry).GetAvailableAsync(ModuleId))
            .Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task A_module_nothing_declares_reads_as_nothing()
    {

        var read = await Source().GetAvailableAsync(ModuleId);

        read.HighestAvailable.Should().BeNull();
        read.Bundled.Should().BeNull();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task An_exact_version_is_read_off_its_own_directory()
    {
        WriteVersionDir("1.0.0", marker: false);
        WriteVersionDir("2.0.0", marker: true);


        var read = await Source().GetAtVersionAsync(Guid.NewGuid().ToString("D"), ModuleId, "2.0.0");

        HasMarker(read.Manifest).Should().BeTrue();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_version_with_no_directory_is_read_off_the_release_table()
    {
        var repositoryId = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: true));

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        HasMarker(read.Manifest).Should().BeTrue();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_directory_reads_as_UNREADABLE_and_never_as_absent()
    {
        WriteRefusedVersionDir("1.0.0");


        var read = await Source().GetAtVersionAsync(Guid.NewGuid().ToString("D"), ModuleId, "1.0.0");

        read.Manifest.Should().BeNull();
        read.Refused.Should().BeTrue();
    }

    [Fact]
    public async Task A_release_row_this_build_refuses_reads_as_UNREADABLE()
    {
        var repositoryId = SeedRelease(
            "2.0.0", """{"deployment":{"schemaVersion":1,"workloads":[{"id":""}]}}""");

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        read.Manifest.Should().BeNull();
        read.Refused.Should().BeTrue();
    }

    [Fact]
    public async Task An_unparseable_release_row_reads_as_UNREADABLE()
    {
        var repositoryId = SeedRelease("2.0.0", "{not json");

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        read.Refused.Should().BeTrue();
    }

    [Fact]
    public async Task A_version_nothing_declares_reads_as_ABSENT()
    {

        var read = await Source().GetAtVersionAsync(Guid.NewGuid().ToString("D"), ModuleId, "9.9.9");

        read.Manifest.Should().BeNull();
        read.Refused.Should().BeFalse("nothing declares this version — that is not the same fact as a refusal");
    }

    [Fact]
    public async Task A_read_of_a_root_nothing_has_touched_parses_nothing()
    {
        WriteVersionDir("1.0.0", marker: false);
        var parses = new List<string>();
        var cache = CountingCache(parses);
        await SettleAsync(cache);
        parses.Clear();

        await Source(cache: cache).GetAvailableAsync(ModuleId);

        parses.Should().BeEmpty("nothing on disk changed, and the stamp has held still");
    }

    [Fact]
    public async Task A_higher_version_that_lands_on_disk_after_a_read_is_served_on_the_next_one()
    {
        WriteVersionDir("1.0.0", marker: false);
        var cache = WarmCache();
        var source = await SettleAsync(cache);

        HasMarker((await source.GetAvailableAsync(ModuleId)).HighestAvailable).Should().BeFalse();

        WriteVersionDir("2.0.0", marker: true);

        HasMarker((await source.GetAvailableAsync(ModuleId)).HighestAvailable).Should().BeTrue(
            "the upgrade is on disk, and nothing told this replica about it");
    }

    [Fact]
    public async Task A_declaration_rewritten_in_place_is_served_on_the_next_read()
    {
        WriteVersionDir("1.0.0", marker: false);
        var cache = WarmCache();
        var source = await SettleAsync(cache);

        HasMarker((await source.GetAvailableAsync(ModuleId)).HighestAvailable).Should().BeFalse();

        WriteVersionDir("1.0.0", marker: true);

        HasMarker((await source.GetAvailableAsync(ModuleId)).HighestAvailable).Should().BeTrue(
            "the declaration under that version changed, and the version number did not");
    }

    [Fact]
    public async Task A_version_whose_directory_is_removed_after_a_read_stops_being_served()
    {
        WriteVersionDir("1.0.0", marker: false);
        var cache = WarmCache();
        var source = await SettleAsync(cache);

        (await source.GetAtVersionAsync(Guid.NewGuid().ToString("D"), ModuleId, "1.0.0")).Manifest
            .Should().NotBeNull();

        Directory.Delete(Path.Combine(root, ModuleId + "-1.0.0"), recursive: true);

        var read = await source.GetAtVersionAsync(Guid.NewGuid().ToString("D"), ModuleId, "1.0.0");

        read.Manifest.Should().BeNull();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_factory_declaration_is_parsed_once_across_passes_and_scopes()
    {
        var registry = WithBundledFactory();

        var first = await Source(registry).GetAvailableAsync(ModuleId);
        var second = await Source(registry).GetAvailableAsync(ModuleId);

        second.Bundled.Should().BeSameAs(first.Bundled);
        memo.ParseCount.Should().Be(1);
    }

    [Fact]
    public async Task An_invalid_factory_declaration_is_parsed_again_and_throws_a_new_exception_every_pass()
    {
        var registry = Registry(new BundledFactory(ModuleId, """{"schemaVersion":1,"workloads":[{"id":""}]}"""));
        var thrown = new List<Exception>();

        for (var pass = 0; pass < 3; pass++)
        {
            try
            {
                await Source(registry).GetAvailableAsync(ModuleId);
            }
            catch (Exception exception)
            {
                thrown.Add(exception);
            }
        }

        thrown.Should().HaveCount(3);
        thrown.Distinct().Should().HaveCount(3, "no exception instance is shared between passes");
        memo.ParseCount.Should().Be(3);
    }

    [Fact]
    public async Task A_factory_whose_declaration_changed_is_parsed_again()
    {
        var first = new BundledFactory(ModuleId, DeploymentJson(marker: false));
        var second = new BundledFactory(ModuleId, DeploymentJson(marker: true));

        HasMarker((await Source(Registry(first)).GetAvailableAsync(ModuleId)).Bundled).Should().BeFalse();
        HasMarker((await Source(Registry(second)).GetAvailableAsync(ModuleId)).Bundled).Should().BeTrue();

        memo.ParseCount.Should().Be(2);
    }

    [Fact]
    public async Task A_release_row_is_parsed_once_while_its_content_is_unchanged()
    {
        var repositoryId = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: true));

        var first = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");
        var second = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        second.Manifest.Should().BeSameAs(first.Manifest);
        HasMarker(second.Manifest).Should().BeTrue();
        memo.ParseCount.Should().Be(1);
        releases.Reads.Should().Be(2, "the row itself is read on every pass");
    }

    [Fact]
    public async Task A_release_row_whose_content_changed_is_parsed_again()
    {
        var repositoryId = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: false));
        var source = Source();
        HasMarker((await source.GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0")).Manifest).Should().BeFalse();

        releases.Rows[(repositoryId, "2.0.0")] = ManifestJson("2.0.0", marker: true);

        HasMarker((await source.GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0")).Manifest).Should().BeTrue();
        memo.ParseCount.Should().Be(2);
    }

    [Theory]
    [InlineData("""{"deployment":{"schemaVersion":1,"workloads":[{"id":""}]}}""")]
    [InlineData("{not json")]
    public async Task A_release_row_that_fails_to_parse_is_parsed_again_every_pass_and_reads_as_unreadable(string manifestJson)
    {
        var repositoryId = SeedRelease("2.0.0", manifestJson);

        (await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0")).Refused.Should().BeTrue();
        (await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0")).Refused.Should().BeTrue();

        memo.ParseCount.Should().Be(2, "a failing parse is not remembered");
    }

    [Fact]
    public async Task A_release_row_that_is_deleted_stops_being_served_from_memory()
    {
        var repositoryId = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: true));
        var source = Source();
        (await source.GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0")).Manifest.Should().NotBeNull();

        releases.Rows.Remove((repositoryId, "2.0.0"));

        var read = await source.GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        read.Manifest.Should().BeNull();
        read.Refused.Should().BeFalse();
    }

    private readonly FakeReleaseManifests releases = new();

    private readonly WorkloadManifestParseMemo memo = new();

    private ReeveWorkloadModuleManifestSource Source(
        PluginRegistry? registry = null, InstalledPluginManifestCache? cache = null)
        => new(
            releases,
            registry ?? Registry(),
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            cache ?? new InstalledPluginManifestCache(),
            memo,
            NullLogger<ReeveWorkloadModuleManifestSource>.Instance);

    private static PluginRegistry Registry(IPluginFactory? factory = null)
        => new(
            factory is null
                ? new Dictionary<string, IPluginFactory>()
                : new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                {
                    [ModuleId] = factory,
                },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static PluginRegistry WithBundledFactory()
        => Registry(new BundledFactory(ModuleId, DeploymentJson(marker: false)));

    private Guid SeedRelease(string version, string manifestJson)
    {
        var repositoryId = Guid.NewGuid();
        releases.Rows[(repositoryId, version)] = manifestJson;
        return repositoryId;
    }

    private static bool HasMarker(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? manifest)
        => manifest?.Workloads.Any(workload =>
            workload.Parameters.Any(parameter => parameter.Name == "markerParam")) == true;

    private readonly AdvanceableClock clock = new(DateTimeOffset.UnixEpoch);

    private InstalledPluginManifestCache CountingCache(List<string> parses)
        => new(
            directory =>
            {
                parses.Add(directory);
                return InstalledPluginManifest.TryRead(directory);
            },
            clock);

    private InstalledPluginManifestCache WarmCache() => new(InstalledPluginManifest.TryRead, clock);

    private async Task<ReeveWorkloadModuleManifestSource> SettleAsync(InstalledPluginManifestCache cache)
    {
        await Source(cache: cache).GetAvailableAsync(ModuleId);
        clock.Advance(TimeSpan.FromSeconds(5));
        var source = Source(cache: cache);
        await source.GetAvailableAsync(ModuleId);
        return source;
    }

    private void WriteVersionDir(string version, bool marker)
    {
        var dir = Path.Combine(root, ModuleId + "-" + version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), ManifestJson(version, marker));
    }

    private void WriteRefusedVersionDir(string version)
    {
        var dir = Path.Combine(root, ModuleId + "-" + version);
        Directory.CreateDirectory(dir);
        var manifest = JsonSerializer.Serialize(new
        {
            pluginTypeId = ModuleId,
            dllAssetName = "Acme.Zwave.dll",
            version,
            deployment = new { schemaVersion = 1, workloads = new[] { new { id = "" } } },
        });
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), manifest);
    }

    private static string ManifestJson(string version, bool marker) => JsonSerializer.Serialize(new
    {
        pluginTypeId = ModuleId,
        dllAssetName = "Acme.Zwave.dll",
        version,
        deployment = JsonSerializer.Deserialize<JsonElement>(DeploymentJson(marker)),
    });

    private static string DeploymentJson(bool marker)
    {
        var parameters = new List<object>
        {
            new { name = "serialPort", type = "devicePath", displayName = "Serial port", required = true },
        };
        if (marker)
        {
            parameters.Add(new { name = "markerParam", type = "text", displayName = "Marker" });
        }

        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            workloads = new[]
            {
                new
                {
                    id = WorkloadId,
                    displayName = "Z-Wave adapter",
                    image = new
                    {
                        @ref = "registry.example.com/reeve/zwave-adapter",
                        digest = "sha256:3333333333333333333333333333333333333333333333333333333333333333",
                        platforms = new[] { "linux/amd64" },
                    },
                    kind = "single-node",
                    health = new { mode = "adapter-session", heartbeatSeconds = 30 },
                    extensions = new { reeve = new { protocol = new { version = "1", minSupported = "1" } } },
                    parameters = parameters.ToArray(),
                },
            },
        });
    }

    private sealed class FakeReleaseManifests : IPluginReleaseManifests
    {
        public Dictionary<(Guid RepositoryId, string Version), string> Rows { get; } = new();

        public int Reads { get; private set; }

        public Task<string?> ReadManifestJsonAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Rows.TryGetValue((repositoryId, version), out var json) ? json : null);
        }
    }

    private sealed class BundledFactory(string pluginTypeId, string deploymentJson) : IPluginFactory
    {
        public string PluginTypeId { get; } = pluginTypeId;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.InputOutput;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public string? DeploymentManifestJson { get; } = deploymentJson;

        public IReevePlugin Create(
            Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
            => throw new NotSupportedException();
    }
}
