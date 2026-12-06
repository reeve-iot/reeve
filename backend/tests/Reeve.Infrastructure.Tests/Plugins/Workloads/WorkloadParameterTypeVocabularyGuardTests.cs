using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed partial class WorkloadParameterTypeVocabularyGuardTests
{
    private static readonly string SchemaPath =
        Path.Combine(AppContext.BaseDirectory, "Plugins", "Workloads", "deployment.schema.json");

    [GeneratedRegex("^[a-z][A-Za-z]*$", RegexOptions.CultureInvariant)]
    private static partial Regex WireGrammar { get; }

    public static IEnumerable<object[]> AllParameterTypes =>
        Enum.GetValues<WorkloadParameterType>().Select(t => new object[] { t });

    public static IEnumerable<object[]> AllNetworkModes =>
        Enum.GetValues<WorkloadNetworkMode>().Select(m => new object[] { m });

    private static string AttributeWire<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var member = typeof(TEnum).GetMember(value.ToString()!).Single();
        var attr = member.GetCustomAttribute<JsonStringEnumMemberNameAttribute>();
        attr.Should().NotBeNull(
            $"{typeof(TEnum).Name}.{value} must carry a [JsonStringEnumMemberName(\"<wire>\")] — that " +
            "attribute is the single source of truth for its wire spelling.");
        return attr!.Name;
    }

    private static MethodInfo ParserMethod(string name)
    {
        var method = typeof(DeploymentManifestParser)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull(
            $"DeploymentManifestParser.{name} is one of the four WorkloadParameterType mirrors; if it was " +
            "renamed or removed, this guard must be re-pointed at its replacement, not deleted.");
        return method!;
    }

    private static string EmittedName(WorkloadParameterType type) =>
        (string)ParserMethod("ParameterTypeName").Invoke(null, [type])!;

    private static WorkloadParameterType? ParsedType(string? wire) =>
        (WorkloadParameterType?)ParserMethod("ParseParameterType").Invoke(null, [wire]);

    private static HashSet<string> SchemaParameterTypeWires()
    {
        File.Exists(SchemaPath).Should().BeTrue(
            $"the schema must be copied to the test output at {SchemaPath}");

        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(SchemaPath));
        var typeEnum = schemaDoc.RootElement
            .GetProperty("$defs").GetProperty("parameter")
            .GetProperty("properties").GetProperty("type")
            .GetProperty("enum");
        return typeEnum.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<string> EverySchemaEnumMember(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("enum") && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String) yield return item.GetString()!;
                        }
                    }

                    foreach (var nested in EverySchemaEnumMember(property.Value)) yield return nested;
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var nested in EverySchemaEnumMember(item)) yield return nested;
                }

                break;
        }
    }

    [Theory]
    [MemberData(nameof(AllParameterTypes))]
    public void Every_parameter_type_carries_a_well_formed_wire_attribute(WorkloadParameterType type)
    {
        var wire = AttributeWire(type);

        wire.Should().NotBeNullOrEmpty($"WorkloadParameterType.{type} must map to a non-empty wire string");
        WireGrammar.IsMatch(wire).Should().BeTrue(
            $"the wire '{wire}' for WorkloadParameterType.{type} must be spec camelCase (^[a-z][A-Za-z]*$)");
        wire.Should().NotBe(type.ToString(),
            $"the wire for WorkloadParameterType.{type} must be its spec spelling, not the PascalCase enum " +
            "name — a '_ => type.ToString()' fallback leaking PascalCase must be caught here.");
    }

    [Fact]
    public void The_four_mirrors_are_set_equal_in_both_directions()
    {
        var attributeWires = Enum.GetValues<WorkloadParameterType>()
            .Select(AttributeWire)
            .ToHashSet(StringComparer.Ordinal);

        var schemaWires = SchemaParameterTypeWires();
        var emittedWires = Enum.GetValues<WorkloadParameterType>()
            .Select(EmittedName)
            .ToHashSet(StringComparer.Ordinal);

        var probe = attributeWires.Union(schemaWires).Union(emittedWires).ToHashSet(StringComparer.Ordinal);
        var acceptedWires = probe.Where(w => ParsedType(w) is not null).ToHashSet(StringComparer.Ordinal);

        schemaWires.Should().BeEquivalentTo(attributeWires,
            "the deployment.schema.json '$defs/parameter/properties/type' enum must be EXACTLY the " +
            "WorkloadParameterType wire vocabulary — no missing type, no phantom type.");

        emittedWires.Should().BeEquivalentTo(attributeWires,
            "DeploymentManifestParser.ParameterTypeName must emit EXACTLY the WorkloadParameterType wire " +
            "vocabulary — a missing arm silently degrades to the PascalCase '_ => type.ToString()'.");

        acceptedWires.Should().BeEquivalentTo(attributeWires,
            "DeploymentManifestParser.ParseParameterType must accept EXACTLY the WorkloadParameterType " +
            "wire vocabulary — a missing arm returns null and the manifest type silently degrades.");

        foreach (var type in Enum.GetValues<WorkloadParameterType>())
        {
            var wire = AttributeWire(type);
            ParsedType(wire).Should().Be(type,
                $"the wire '{wire}' must reverse-parse back to WorkloadParameterType.{type}");
            EmittedName(type).Should().Be(wire,
                $"ParameterTypeName must spell WorkloadParameterType.{type} as '{wire}'");
        }
    }

    [Fact]
    public void The_schema_string_shaped_default_list_names_only_real_parameter_types()
    {
        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(SchemaPath));
        var stringShaped = schemaDoc.RootElement
            .GetProperty("$defs").GetProperty("parameter")
            .GetProperty("allOf")[0]
            .GetProperty("if").GetProperty("properties").GetProperty("type").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);

        stringShaped.Should().BeSubsetOf(SchemaParameterTypeWires(),
            "the string-shaped-default 'if' list may only name parameter types the 'type' enum declares " +
            "(a phantom here silently applies the string-default rule to nothing).");
    }

    [Theory]
    [MemberData(nameof(AllNetworkModes))]
    public void Every_network_mode_carries_a_well_formed_wire_attribute(WorkloadNetworkMode mode)
    {
        var wire = AttributeWire(mode);

        wire.Should().NotBeNullOrEmpty($"WorkloadNetworkMode.{mode} must map to a non-empty wire string");
        WireGrammar.IsMatch(wire).Should().BeTrue(
            $"the wire '{wire}' for WorkloadNetworkMode.{mode} must be spec camelCase (^[a-z][A-Za-z]*$)");
        wire.Should().NotBe(mode.ToString(),
            $"the wire for WorkloadNetworkMode.{mode} must be its spec spelling, not the PascalCase enum name " +
            "— the wire enum is serialized by attribute, never by ToString().");
    }

    [Fact]
    public void The_manifest_schema_declares_no_network_mode_enum()
    {
        var modeWires = Enum.GetValues<WorkloadNetworkMode>()
            .Select(AttributeWire)
            .ToHashSet(StringComparer.Ordinal);

        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(SchemaPath));
        var everyEnumMember = EverySchemaEnumMember(schemaDoc.RootElement).ToHashSet(StringComparer.Ordinal);

        everyEnumMember.Should().Contain("text",
            "the schema-wide enum walk must reach $defs/parameter/properties/type — otherwise the " +
            "network-mode absence assertion below would pass vacuously.");

        everyEnumMember.Overlaps(modeWires).Should().BeFalse(
            "WorkloadNetworkMode is NOT a manifest vocabulary: it has TWO mirrors — the C# wire enum " +
            "and the frontend contract union — and its operator-facing value list travels as the reserved " +
            "descriptor's enumValues. No enum anywhere in deployment.schema.json may name " +
            $"{string.Join("/", modeWires.OrderBy(w => w, StringComparer.Ordinal))}.");
    }

    [Theory]
    [MemberData(nameof(AllNetworkModes))]
    public void No_parser_switch_maps_a_network_mode_wire(WorkloadNetworkMode mode)
    {
        var wire = AttributeWire(mode);

        ParsedType(wire).Should().BeNull(
            $"ParseParameterType('{wire}') must NOT resolve — the parser's two switches map parameter TYPES, " +
            "and WorkloadNetworkMode is not one of them.");

        Enum.GetValues<WorkloadParameterType>().Select(EmittedName).Should().NotContain(wire,
            $"ParameterTypeName must never emit '{wire}' — a WorkloadNetworkMode wire is not a parameter type.");
    }
}
