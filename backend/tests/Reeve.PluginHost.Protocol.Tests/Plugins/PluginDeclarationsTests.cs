using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PluginDeclarationsTests
{
    private static JsonElement Written(PluginDeclaration declaration) =>
        JsonDocument.Parse(PluginDeclarations.ToNode(declaration).ToJsonString()).RootElement.Clone();

    private static JsonElement Edited(PluginDeclaration declaration, Action<JsonObject> edit)
    {
        var node = PluginDeclarations.ToNode(declaration).AsObject();
        edit(node);
        return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }

    private static JsonObject Reversed(JsonObject source)
    {
        var copy = new JsonObject();
        foreach (var member in source.Reverse())
        {
            copy[member.Key] = member.Value switch
            {
                JsonObject inner => Reversed(inner),
                JsonArray array => ReversedArray(array),
                var other => other?.DeepClone(),
            };
        }

        return copy;
    }

    private static JsonArray ReversedArray(JsonArray source)
    {
        var copy = new JsonArray();
        foreach (var item in source)
        {
            copy.Add(item is JsonObject inner ? Reversed(inner) : item?.DeepClone());
        }

        return copy;
    }

    [Fact]
    public void A_declaration_survives_a_write_and_a_read()
    {
        var original = DeclarationSamples.Full();

        var reading = PluginDeclarations.Read(Written(original));

        reading.Problem.Should().BeNull();
        PluginDeclarations.FirstDifference(original, reading.Declaration!).Should().BeNull();
    }

    [Fact]
    public void Member_order_and_matcher_key_order_do_not_change_the_canonical_form()
    {
        var original = DeclarationSamples.Full();
        var shuffled = JsonDocument.Parse(Reversed(PluginDeclarations.ToNode(original).AsObject()).ToJsonString()).RootElement.Clone();

        var reading = PluginDeclarations.Read(shuffled);

        reading.Problem.Should().BeNull();
        PluginDeclarations.Canonical(reading.Declaration!).Should().Be(PluginDeclarations.Canonical(original));
        PluginDeclarations.Canonical(original).Should().NotContain("schemaVersion").And.NotContain("\": ").And.NotContain(", ");
    }

    [Fact]
    public void An_unknown_member_is_skipped_and_is_no_difference()
    {
        var original = DeclarationSamples.Full();
        var section = Edited(original, node =>
        {
            node["later"] = 1;
            node["factory"]!["laterToo"] = JsonValue.Create("x");
            node["parts"]!["blocks"]![0]!["laterBlock"] = new JsonArray(1, 2);
        });

        var reading = PluginDeclarations.Read(section);

        reading.Problem.Should().BeNull();
        PluginDeclarations.FirstDifference(original, reading.Declaration!).Should().BeNull();
    }

    [Fact]
    public void A_later_schema_version_reads_as_this_one()
    {
        var section = Edited(DeclarationSamples.Full(), node => node["schemaVersion"] = PluginDeclarationSchema.Current + 5);

        var reading = PluginDeclarations.Read(section);

        reading.Problem.Should().BeNull();
        reading.Declaration!.SchemaVersion.Should().Be(PluginDeclarationSchema.Current);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    [InlineData("missing")]
    public void A_schema_version_below_the_minimum_is_a_problem(string version)
    {
        var section = Edited(DeclarationSamples.Full(), node =>
        {
            if (version == "missing")
            {
                node.Remove("schemaVersion");
            }
            else
            {
                node["schemaVersion"] = JsonNode.Parse(version);
            }
        });

        var reading = PluginDeclarations.Read(section);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().NotBeNullOrWhiteSpace();
        if (version == "0")
        {
            reading.Problem.Should().Contain("schema version 0").And.Contain("reeve-plugindev");
        }
    }

    [Fact]
    public void A_section_that_is_not_an_object_is_a_problem()
    {
        var reading = PluginDeclarations.Read(JsonDocument.Parse("[1]").RootElement);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("supportsConfigFlow")]
    [InlineData("prefill")]
    [InlineData("options")]
    public void A_missing_required_member_is_a_problem_that_names_its_path_and_no_value(string member)
    {
        var section = Edited(DeclarationSamples.Full(), node =>
        {
            var owner = member switch
            {
                "prefill" => node["factory"]!["discoveryMatchers"]![0]!.AsObject(),
                "options" => node["factory"]!["configurationSchema"]![1]!.AsObject(),
                _ => node["factory"]!.AsObject(),
            };
            owner.Remove(member);
        });

        var reading = PluginDeclarations.Read(section);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().Contain("factory").And.NotContain(DeclarationSamples.DisplayName);
    }

    [Fact]
    public void A_null_dictionary_value_is_a_problem_that_names_the_dictionary_and_no_key()
    {
        var section = Edited(DeclarationSamples.Full(), node => node["factory"]!["discoveryMatchers"]![0]!["criteria"]!["secretkey"] = null);

        var reading = PluginDeclarations.Read(section);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().StartWith("declared.factory.discoveryMatchers[0].criteria").And.NotContain("secretkey");
    }

    [Theory]
    [InlineData("criteria")]
    [InlineData("prefill")]
    public void A_wrong_kind_of_dictionary_value_is_a_problem_that_names_the_dictionary_and_no_key(string dictionary)
    {
        var section = Edited(DeclarationSamples.Full(), node => node["factory"]!["discoveryMatchers"]![0]![dictionary]!["secretkey"] = 7);

        var reading = PluginDeclarations.Read(section);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().Be($"The declaration is malformed at declared.factory.discoveryMatchers[0].{dictionary}.");
    }

    [Fact]
    public void A_wrong_kind_of_member_is_a_problem_that_names_its_path_and_no_value()
    {
        var section = Edited(DeclarationSamples.Full(), node => node["parts"]!["blocks"]![1]!["inputs"]![0]!["isRequired"] = "no-bool-secret");

        var reading = PluginDeclarations.Read(section);

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().Contain("parts.blocks[1].inputs[0]").And.NotContain("no-bool-secret");
    }

    [Fact]
    public void A_category_that_is_not_a_name_is_a_problem()
    {
        var section = Edited(DeclarationSamples.Full(), node => node["factory"]!["category"] = 1);

        PluginDeclarations.Read(section).Problem.Should().Contain("factory.category");
    }

    [Fact]
    public void A_refused_declaration_is_a_problem_with_the_refusal()
    {
        var oversized = DeclarationSamples.Of(null, blocks: DeclarationSamples.Many(PluginDeclarationRules.MaxBlocks + 1, index => DeclarationSamples.Block("demo." + index)));

        var reading = PluginDeclarations.Read(Written(oversized));

        reading.Declaration.Should().BeNull();
        reading.Problem.Should().StartWith("declared.parts.blocks");
    }

    [Fact]
    public void A_changed_port_type_differs_at_its_path()
    {
        var original = DeclarationSamples.Full();
        var blocks = original.Parts.Blocks.ToList();
        blocks[1] = blocks[1] with { Inputs = [blocks[1].Inputs[0] with { Type = "Secret" }, blocks[1].Inputs[1]] };
        var changed = original with { Parts = original.Parts with { Blocks = blocks } };

        var difference = PluginDeclarations.FirstDifference(original, changed);

        difference.Should().Be("parts.blocks[1].inputs[0].type");
        difference.Should().NotContain("Secret").And.NotContain("Collection");
    }

    [Fact]
    public void A_reordered_port_list_is_a_difference()
    {
        var original = DeclarationSamples.Full();
        var blocks = original.Parts.Blocks.ToList();
        blocks[0] = blocks[0] with { Inputs = blocks[0].Inputs.Reverse().ToList() };
        var changed = original with { Parts = original.Parts with { Blocks = blocks } };

        PluginDeclarations.FirstDifference(original, changed).Should().Be("parts.blocks[0].inputs[0].displayName");
    }

    [Fact]
    public void A_longer_list_differs_at_the_list()
    {
        var original = DeclarationSamples.Full();
        var changed = original with { Parts = original.Parts with { Blocks = [.. original.Parts.Blocks, DeclarationSamples.Block("demo.gamma")] } };

        PluginDeclarations.FirstDifference(original, changed).Should().Be("parts.blocks");
    }

    [Fact]
    public void A_factory_on_one_side_only_differs_at_factory()
    {
        var original = DeclarationSamples.Full();
        var without = original with { Factory = null };

        PluginDeclarations.FirstDifference(original, without).Should().Be("factory");
        PluginDeclarations.FirstDifference(without, original).Should().Be("factory");
    }

    [Fact]
    public void A_changed_matcher_criterion_differs_at_the_dictionary_and_names_no_key()
    {
        var original = DeclarationSamples.Full();
        var matcher = original.Factory!.DiscoveryMatchers[0];
        var changed = original with
        {
            Factory = original.Factory with
            {
                DiscoveryMatchers = [matcher with { Criteria = new Dictionary<string, string> { ["service"] = "_other._tcp", ["domain"] = "local" } }],
            },
        };

        var difference = PluginDeclarations.FirstDifference(original, changed);

        difference.Should().Be("factory.discoveryMatchers[0].criteria");
    }

    [Fact]
    public void Categories_and_field_types_are_written_as_strings()
    {
        var node = PluginDeclarations.ToNode(DeclarationSamples.Full());

        node["factory"]!["category"]!.GetValue<string>().Should().Be(nameof(PluginCategory.InputOutput));
        node["factory"]!["configurationSchema"]![1]!["type"]!.GetValue<string>().Should().Be(nameof(PluginConfigFieldType.Select));
        node["schemaVersion"]!.GetValue<int>().Should().Be(PluginDeclarationSchema.Current);
    }

    [Fact]
    public void The_declaration_of_a_type_descriptor_carries_its_factory_and_parts()
    {
        var full = DeclarationSamples.Full();
        var descriptor = new PluginTypeDescriptor("demo", full.Factory, full.Parts);

        var declaration = PluginDeclarations.Of(descriptor);

        declaration.SchemaVersion.Should().Be(PluginDeclarationSchema.Current);
        PluginDeclarations.FirstDifference(full, declaration).Should().BeNull();
    }
}
