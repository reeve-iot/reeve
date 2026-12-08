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
