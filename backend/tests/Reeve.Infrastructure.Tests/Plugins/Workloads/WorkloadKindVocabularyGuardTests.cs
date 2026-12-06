using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed partial class WorkloadKindVocabularyGuardTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private const string Digest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly string SchemaPath =
        Path.Combine(AppContext.BaseDirectory, "Plugins", "Workloads", "deployment.schema.json");

    [GeneratedRegex("^[a-z][a-z-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex WireGrammar { get; }

    public static IEnumerable<object[]> AllKinds =>
        Enum.GetValues<WorkloadKind>().Select(k => new object[] { k });

    private static string AttributeWire(WorkloadKind kind)
    {
        var member = typeof(WorkloadKind).GetMember(kind.ToString()).Single();
        var attr = member.GetCustomAttribute<JsonStringEnumMemberNameAttribute>();
        attr.Should().NotBeNull(
            $"WorkloadKind.{kind} must carry a [JsonStringEnumMemberName(\"<wire>\")] — that attribute is " +
            "the single source of truth for its wire spelling.");
        return attr!.Name;
    }

    private static string MinimalDeployment(string kindWire) => $$"""
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "{{Digest}}" },
      "kind": "{{kindWire}}",
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """;

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Every_kind_carries_a_well_formed_wire_attribute(WorkloadKind kind)
    {
        var wire = AttributeWire(kind);

        wire.Should().NotBeNullOrEmpty($"WorkloadKind.{kind} must map to a non-empty wire string");
        WireGrammar.IsMatch(wire).Should().BeTrue(
            $"the wire '{wire}' for WorkloadKind.{kind} must be lowercase-hyphen-only (^[a-z][a-z-]*$)");
        wire.Should().NotBe(kind.ToString(),
            $"the wire for WorkloadKind.{kind} must be its spec spelling, not the PascalCase enum name — " +
            "a '_ => kind.ToString()' fallback leaking PascalCase must be caught here.");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Attribute_wire_round_trips_through_ParseKind(WorkloadKind kind)
    {
        var wire = AttributeWire(kind);

        using var doc = JsonDocument.Parse(MinimalDeployment(wire));
        var model = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);

        errors.Should().BeEmpty(
            $"a manifest with kind '{wire}' must parse cleanly — the parser's ParseKind must recognise it");
        model.Should().NotBeNull();
        model!.Workloads.Should().ContainSingle();
        model.Workloads[0].Kind.Should().Be(kind,
            $"the wire '{wire}' must reverse-parse back to WorkloadKind.{kind} (round-trip)");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void SummaryBuilder_emits_the_attribute_wire(WorkloadKind kind)
    {
        var wire = AttributeWire(kind);

        using var doc = JsonDocument.Parse(MinimalDeployment(wire));
        var model = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);
        errors.Should().BeEmpty();

        var summary = WorkloadDeploymentSummaryBuilder.Build(model);

        summary.Should().NotBeNull();
        summary!.WorkloadKinds.Should().ContainSingle().Which.Should().Be(wire,
            $"the summary projection (KindToWire) must spell WorkloadKind.{kind} as '{wire}'");
    }

    [Fact]
    public void Schema_kind_enum_matches_the_attribute_wires_exactly()
    {
        var attributeWires = Enum.GetValues<WorkloadKind>()
            .Select(AttributeWire)
            .ToHashSet(StringComparer.Ordinal);

        File.Exists(SchemaPath).Should().BeTrue(
            $"the schema must be copied to the test output at {SchemaPath}");

        using var schemaDoc = JsonDocument.Parse(File.ReadAllText(SchemaPath));
        var kindEnum = schemaDoc.RootElement
            .GetProperty("$defs").GetProperty("workload")
            .GetProperty("properties").GetProperty("kind")
            .GetProperty("enum");
        var schemaWires = kindEnum.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);

        schemaWires.Should().BeEquivalentTo(attributeWires,
            "the deployment.schema.json 'kind' enum must be EXACTLY the WorkloadKind wire vocabulary — " +
            "no missing kind, no phantom kind (single-source-of-truth).");
    }
}
