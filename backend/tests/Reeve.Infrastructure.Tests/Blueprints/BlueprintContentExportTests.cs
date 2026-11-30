using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Blueprints;
using Reeve.Infrastructure.Blueprints;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintContentExportTests
{
    private static JsonObject Export() => new()
    {
        ["schemaVersion"] = "1",
        ["exportedAtUtc"] = "2026-05-01T00:00:00+00:00",
        ["name"] = "Toggle",
        ["description"] = null,
        ["definitionJson"] = "{}",
        ["inputParametersJson"] = null,
        ["outputParametersJson"] = null,
    };

    [Fact]
    public void A_blueprint_is_read_as_the_export_it_carries_beside_its_own_members()
    {
        var content = Export();
        content["id"] = "toggle-switch-power";
        content["author"] = "Reeve";
        content["tags"] = new JsonArray("switch");
        content["version"] = "1.0.0";
        content["inputs"] = new JsonArray(new JsonObject { ["name"] = "switch", ["label"] = "Switch" });

        var export = BlueprintContentExport.Read(content.ToJsonString(), "toggle");

        export!.Name.Should().Be("Toggle");
        export.DefinitionJson.Should().Be("{}");
    }

    [Fact]
    public void A_changelog_is_a_member_of_a_blueprint_and_does_not_stop_its_export_being_read()
    {
        var content = Export();
        content["changelog"] = "Fixes the toggle";

        var export = BlueprintContentExport.Read(content.ToJsonString(), "toggle");

        export!.Name.Should().Be("Toggle");
    }

    [Fact]
    public void A_member_that_neither_the_blueprint_nor_the_export_has_is_refused_by_name()
    {
        var content = Export();
        content["isEnabled"] = true;

        var read = () => BlueprintContentExport.Read(content.ToJsonString(), "toggle");

        read.Should().Throw<BlueprintContentMemberUnknownException>()
            .Which.Should().Match<BlueprintContentMemberUnknownException>(e => e.Member == "isEnabled" && e.BlueprintId == "toggle");
    }

    [Fact]
    public void A_member_of_the_export_with_a_value_it_cannot_hold_is_a_read_failure_not_an_unknown_member()
    {
        var content = Export();
        content["name"] = new JsonArray();

        var read = () => BlueprintContentExport.Read(content.ToJsonString(), "toggle");

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void Content_that_is_not_an_object_is_refused()
    {
        var read = () => BlueprintContentExport.Read("[1]", "toggle");

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_published_schema_lists_exactly_the_members_the_reader_accepts()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "schemas", "blueprints.schema.json")))
            directory = directory.Parent;
        directory.Should().NotBeNull("the schema is read from the repository's schemas directory");
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "schemas", "blueprints.schema.json")))!.AsObject();

        schema["additionalProperties"]!.GetValue<bool>().Should().BeFalse("a member the reader refuses must not validate");
        var listed = schema["properties"]!.AsObject().Select(pair => pair.Key).ToList();

        listed.Select(name => name.ToLowerInvariant()).Order().Should()
            .Equal(BlueprintContentExport.AcceptedMembers.Select(name => name.ToLowerInvariant()).Order());
    }
}
