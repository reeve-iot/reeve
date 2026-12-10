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

    private static (WorkloadParameter? Parameter, IReadOnlyList<DeploymentValidationError> Errors) ParseParameter(string wire)
    {
        object parameter = wire == AttributeWire(WorkloadParameterType.Enum)
            ? new { name = "VALUE", type = wire, required = false, enumValues = new[] { "on", "off" } }
            : new { name = "VALUE", type = wire, required = false };
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            workloads = new object[]
            {
                new
                {
                    id = "adapter",
                    displayName = "Adapter",
                    image = new
                    {
                        @ref = "registry.example.com/adapter",
                        digest = "sha256:" + new string('0', 64),
                    },
                    kind = "service",
                    parameters = new[] { parameter },
                    health = new { mode = "container" },
                },
            },
        });
        var deployment = DeploymentManifestParser.Parse(JsonElement.Parse(manifest), [], out var errors);
        return (deployment?.Workloads.Single().Parameters.Single(), errors);
    }

    private static string SerializedWire(WorkloadParameter parameter) =>
        JsonElement.Parse(JsonSerializer.Serialize(parameter.Type)).GetString()!;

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
    [Theory]
    [MemberData(nameof(AllParameterTypes))]
    public void The_parser_reads_every_parameter_type_wire_and_serializes_it_back_unchanged(WorkloadParameterType type)
    {
        var wire = AttributeWire(type);

        var (parameter, errors) = ParseParameter(wire);

        errors.Should().BeEmpty($"a manifest declaring a '{wire}' parameter must parse");
        parameter!.Type.Should().Be(type, $"the wire '{wire}' must parse to WorkloadParameterType.{type}");
        SerializedWire(parameter).Should().Be(wire,
            $"WorkloadParameterType.{type} must serialize back to the wire it was parsed from");
    }
    [Theory]
    [MemberData(nameof(AllNetworkModes))]
    public void No_parameter_type_accepts_a_network_mode_wire(WorkloadNetworkMode mode)
    {
        var wire = AttributeWire(mode);

        var (_, errors) = ParseParameter(wire);

        errors.Should().ContainSingle(
                $"a parameter typed '{wire}' must be refused: a WorkloadNetworkMode wire is not a parameter type")
            .Which.Code.Should().Be(DeploymentValidationCodes.UnknownEnumValue);
        Enum.GetValues<WorkloadParameterType>().Select(AttributeWire).Should().NotContain(wire,
            $"no WorkloadParameterType may share the wire '{wire}' with a WorkloadNetworkMode");
    }
}
