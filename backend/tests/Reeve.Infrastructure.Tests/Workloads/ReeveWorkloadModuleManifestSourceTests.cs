using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workloads;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ReeveWorkloadModuleManifestSourceTests
{
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "zwave-adapter";

    [Fact]
    public async Task The_installed_declaration_is_the_candidate()
    {
        InstallVersion("2.0.0", marker: true);

        var read = await Source().GetAvailableAsync(ModuleId);

        HasMarker(read.HighestAvailable).Should().BeTrue();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_installed_declaration_sets_the_refusal_bit_and_offers_no_candidate()
    {
        InstallRefusedVersion("1.0.0");

        var read = await Source().GetAvailableAsync(ModuleId);

        read.Refused.Should().BeTrue();
        read.HighestAvailable.Should().BeNull("a refused declaration is not a candidate");
    }

    [Fact]
    public async Task A_module_nothing_declares_reads_as_nothing()
    {

        var read = await Source().GetAvailableAsync(ModuleId);

        read.HighestAvailable.Should().BeNull();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task The_installed_version_is_read_off_its_row()
    {
        var repositoryId = InstallVersion("2.0.0", marker: true);

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        HasMarker(read.Manifest).Should().BeTrue();
        read.Refused.Should().BeFalse();
        releases.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_version_of_another_repository_is_not_answered_from_the_installed_row()
    {
        InstallVersion("2.0.0", marker: true);
        var other = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: false));

        var read = await Source().GetAtVersionAsync(other.ToString("D"), ModuleId, "2.0.0");

        read.Manifest.Should().NotBeNull();
        HasMarker(read.Manifest).Should().BeFalse();
    }

    [Fact]
    public async Task A_version_that_is_not_installed_is_read_off_the_release_table()
    {
        var repositoryId = SeedRelease("2.0.0", ManifestJson("2.0.0", marker: true));

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "2.0.0");

        HasMarker(read.Manifest).Should().BeTrue();
        read.Refused.Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_installed_version_reads_as_UNREADABLE_and_never_as_absent()
    {
        var repositoryId = InstallRefusedVersion("1.0.0");

        var read = await Source().GetAtVersionAsync(repositoryId.ToString("D"), ModuleId, "1.0.0");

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
    public async Task A_release_row_is_parsedOnce_while_its_content_is_unchanged()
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
    public async Task A_release_row_whose_content_changed_is_parsedAgain()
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
    public async Task A_release_row_that_fails_to_parse_is_parsedAgain_every_pass_and_reads_as_unreadable(string manifestJson)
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

    private readonly FakePluginInstallationRecords installations = new();

    private ReeveWorkloadModuleManifestSource Source() =>
        new(releases, installations, memo, NullLogger<ReeveWorkloadModuleManifestSource>.Instance);

    private Guid SeedRelease(string version, string manifestJson)
    {
        var repositoryId = Guid.NewGuid();
        releases.Rows[(repositoryId, version)] = manifestJson;
        return repositoryId;
    }

    private static bool HasMarker(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? manifest)
        => manifest?.Workloads.Any(workload =>
            workload.Parameters.Any(parameter => parameter.Name == "markerParam")) == true;

    private Guid Install(string version, string manifestJson)
    {
        var row = installations.Add(ModuleId, version);
        row.SetArtifactSnapshot(new string('a', 64), manifestJson);
        return row.RepositoryId;
    }

    private Guid InstallVersion(string version, bool marker) => Install(version, ManifestJson(version, marker));

    private Guid InstallRefusedVersion(string version) => Install(version, JsonSerializer.Serialize(new
    {
        pluginTypeId = ModuleId,
        dllAssetName = "Acme.Zwave.dll",
        version,
        deployment = new { schemaVersion = 1, workloads = new[] { new { id = "" } } },
    }));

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
}
