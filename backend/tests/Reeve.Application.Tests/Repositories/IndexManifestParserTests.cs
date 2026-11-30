using AwesomeAssertions;
using Reeve.Application.Repositories;
using Xunit;

namespace Reeve.Application.Tests.Repositories;

public class IndexManifestParserTests
{
    [Fact]
    public void Parses_mixed_entries()
    {
        var json = """
        {
          "schemaVersion": 1,
          "generatedAtUtc": "2026-05-31T08:00:00Z",
          "entries": [
            { "type": "plugin", "id": "acme.thermostat", "source": "oci", "ref": "registry.example.com/acme/thermostat:1.4.2", "version": "1.4.2", "digest": "sha256:aaa" },
            { "type": "widget", "id": "acme.gauge", "source": "github-release", "repo": "acme/gauge", "version": "0.9.0", "digest": "sha256:bbb" },
            { "type": "blueprint", "id": "acme.away", "source": "raw", "repo": "acme/blueprints", "ref": "master", "version": "1.1.0" },
            { "type": "plugin", "id": "acme.retired", "yanked": true, "reason": "CVE-1234" }
          ]
        }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.SchemaVersion.Should().Be(1);
        manifest.GeneratedAtUtc.Should().NotBeNull();
        manifest.Entries.Should().HaveCount(4);
        manifest.Entries[0].Source.Should().Be("oci");
        manifest.Entries[0].Digest.Should().Be("sha256:aaa");
        manifest.Entries[3].Yanked.Should().BeTrue();
        manifest.Entries[3].Reason.Should().Be("CVE-1234");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{ "entries": [] }""")]
    [InlineData("""{ "schemaVersion": 2, "entries": [] }""")]
    [InlineData("""{ "schemaVersion": 1 }""")]
    public void Rejects_invalid_envelope(string json)
    {
        var act = () => IndexManifestParser.Parse(json);
        act.Should().Throw<IndexManifestException>();
    }

    [Fact]
    public void Unknown_resource_type_is_warned_and_skipped()
    {
        var json = """
        {
          "schemaVersion": 1,
          "entries": [
            { "type": "theme", "id": "midnight", "source": "raw", "repo": "acme/themes", "version": "1.0.0" },
            { "type": "plugin", "id": "acme.thermostat", "source": "oci", "ref": "registry.example.com/acme/thermostat:1.4.2", "version": "1.4.2" }
          ]
        }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Should().ContainSingle("the unknown-type entry is skipped, not thrown, leaving only the valid plugin")
            .Which.Type.Should().Be("plugin");
    }

    [Fact]
    public void Rejects_live_entry_without_source_or_version()
    {
        var json = """{ "schemaVersion": 1, "entries": [ { "type": "plugin", "id": "x" } ] }""";
        var act = () => IndexManifestParser.Parse(json);
        act.Should().Throw<IndexManifestException>().WithMessage("*source*");
    }

    [Fact]
    public void Allows_yanked_entry_without_source()
    {
        var json = """{ "schemaVersion": 1, "entries": [ { "type": "plugin", "id": "x", "yanked": true } ] }""";
        var manifest = IndexManifestParser.Parse(json);
        manifest.Entries.Should().ContainSingle().Which.Yanked.Should().BeTrue();
    }

    [Fact]
    public void A_duplicate_entry_is_warned_and_the_first_kept()
    {
        var json = """
        {
          "schemaVersion": 1,
          "entries": [
            { "type": "plugin", "id": "acme.thermostat", "source": "oci", "ref": "registry.example/acme/thermostat:1.4.2", "version": "1.4.2" },
            { "type": "plugin", "id": "acme.thermostat", "source": "oci", "ref": "registry.example/acme/thermostat:9.9.9", "version": "9.9.9" },
            { "type": "widget", "id": "acme.thermostat", "source": "oci", "ref": "registry.example/acme/gauge:1.0.0", "version": "1.0.0" }
          ]
        }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Select(e => (e.Type, e.Version)).Should().Equal(("plugin", "1.4.2"), ("widget", "1.0.0"));
        manifest.EntryWarnings.Should().ContainSingle();
    }

    [Fact]
    public void An_entry_whose_id_differs_only_by_padding_is_a_duplicate()
    {
        var json = """
        {
          "schemaVersion": 1,
          "entries": [
            { "type": "plugin", "id": "acme.thermostat", "source": "oci", "ref": "registry.example/acme/thermostat:1.4.2", "version": "1.4.2" },
            { "type": "plugin", "id": "acme.thermostat ", "source": "oci", "ref": "registry.example/acme/thermostat:9.9.9", "version": "9.9.9" }
          ]
        }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Should().ContainSingle().Which.Version.Should().Be("1.4.2");
        manifest.EntryWarnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData("id")]
    [InlineData("source")]
    [InlineData("repo")]
    [InlineData("ref")]
    [InlineData("version")]
    [InlineData("digest")]
    [InlineData("reason")]
    public void An_entry_with_a_field_longer_than_the_host_stores_is_warned_and_skipped(string field)
    {
        var fields = new Dictionary<string, string>
        {
            ["type"] = "plugin", ["id"] = "acme.long", ["source"] = "oci", ["repo"] = "acme/long",
            ["ref"] = "registry.example/acme/long:1.0.0", ["version"] = "1.0.0", ["digest"] = "sha256:abc", ["reason"] = "none",
        };
        fields[field] = new string('x', 501);
        var json = $$"""
        { "schemaVersion": 1, "entries": [
          {{System.Text.Json.JsonSerializer.Serialize(fields)}},
          { "type": "plugin", "id": "acme.ok", "source": "oci", "ref": "registry.example/acme/ok:1.0.0", "version": "1.0.0" } ] }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Should().ContainSingle().Which.Id.Should().Be("acme.ok");
        manifest.EntryWarnings.Should().ContainSingle();
    }

    [Fact]
    public void Fields_at_the_stored_length_are_kept()
    {
        var json = $$"""
        { "schemaVersion": 1, "entries": [
          { "type": "widget", "id": "{{new string('i', IndexManifestLimits.Id)}}", "source": "oci",
            "ref": "{{new string('r', IndexManifestLimits.Ref)}}", "version": "{{new string('v', IndexManifestLimits.Version)}}",
            "reason": "{{new string('n', IndexManifestLimits.Reason)}}" } ] }
        """;

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Should().ContainSingle();
        manifest.EntryWarnings.Should().BeEmpty();
    }

    private const string Registry = "registry.example/";

    public static TheoryData<string, string, string?, string?, bool> EntriesByTheRowTheyBecome => new()
    {
        { "plugin", "github-release", new string('r', IndexManifestLimits.PluginRepositorySlug), null, true },
        { "plugin", "github-release", new string('r', IndexManifestLimits.PluginRepositorySlug + 1), null, false },
        { "plugin", "oci", null, Registry + new string('r', IndexManifestLimits.PluginRepositorySlug - Registry.Length) + "@sha256:" + new string('a', 64), true },
        { "plugin", "oci", null, Registry + new string('r', IndexManifestLimits.PluginRepositorySlug - Registry.Length + 1) + ":1.0.0", false },
        { "plugin", "oci", new string('r', IndexManifestLimits.Repo), Registry + "acme/a:1.0.0", true },
        { "blueprint", "raw", "acme/blueprints", new string('b', IndexManifestLimits.BlueprintRepositoryBranch), true },
        { "blueprint", "raw", "acme/blueprints", new string('b', IndexManifestLimits.BlueprintRepositoryBranch + 1), false },
        { "widget", "release", new string('w', IndexManifestLimits.Repo), new string('t', IndexManifestLimits.Ref), true },
    };

    [Theory]
    [MemberData(nameof(EntriesByTheRowTheyBecome))]
    public void An_entry_longer_than_the_repository_row_it_becomes_is_warned_and_skipped(
        string type, string source, string? repo, string? reference, bool kept)
    {
        var entry = new Dictionary<string, string?>
        {
            ["type"] = type, ["id"] = "acme.entry", ["source"] = source, ["repo"] = repo, ["ref"] = reference, ["version"] = "1.0.0",
        };
        var json = $$"""{ "schemaVersion": 1, "entries": [ {{System.Text.Json.JsonSerializer.Serialize(entry)}} ] }""";

        var manifest = IndexManifestParser.Parse(json);

        manifest.Entries.Should().HaveCount(kept ? 1 : 0);
        manifest.EntryWarnings.Should().HaveCount(kept ? 0 : 1);
    }
}
