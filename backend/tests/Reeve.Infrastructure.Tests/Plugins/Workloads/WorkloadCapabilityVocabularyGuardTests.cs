using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginDev;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Manifest;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadCapabilityVocabularyGuardTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private static readonly IReadOnlyDictionary<string, string?> NoParameters = new Dictionary<string, string?>();

    private const string Digest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly string SchemaPath =
        Path.Combine(AppContext.BaseDirectory, "Plugins", "Workloads", "deployment.schema.json");

    private static readonly Lazy<CorvusSchema> Schema = new(() => SchemaEvaluator.BuildFromFile(SchemaPath));

    public static TheoryData<WorkloadCapability> AllCapabilities => new(Enum.GetValues<WorkloadCapability>());

    private static string AttributeWire(WorkloadCapability capability)
    {
        var member = typeof(WorkloadCapability).GetMember(capability.ToString()).Single();
        var attr = member.GetCustomAttribute<JsonStringEnumMemberNameAttribute>();
        attr.Should().NotBeNull($"WorkloadCapability.{capability} must carry its wire spelling");
        return attr!.Name;
    }

    private static string Deployment(string privilegesJson) => $$"""
    { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
      "image": { "ref": "r", "digest": "{{Digest}}" },
      "kind": "single-node",
      "privileges": {{privilegesJson}},
      "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
    """;

    private static string RootDeployment(string wire) =>
        Deployment($$"""{ "runAsRoot": true, "capabilities": ["{{wire}}"] }""");

    [Theory]
    [MemberData(nameof(AllCapabilities))]
    public void The_summary_and_the_consent_lines_name_the_capability_by_its_wire(WorkloadCapability capability)
    {
        var wire = AttributeWire(capability);
        using var doc = JsonDocument.Parse(RootDeployment(wire));
        var model = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);
        errors.Should().BeEmpty();

        var summary = WorkloadDeploymentSummaryBuilder.Build(model);
        var requirements = WorkloadPrivilegeRequirements.FromWorkload(model!.Workloads.Single(), new Dictionary<string, string>());
        var lines = ConsentPrivilegeCatalog.Project(requirements, NoParameters);

        summary!.Privileges.Should().Contain($"capability:{wire}");
        lines.Should().ContainSingle(l => l.Code == $"capability.{wire}")
            .Which.Label.Should().StartWith($"Grants the Linux capability {wire}");
    }

    [Theory]
    [MemberData(nameof(AllCapabilities))]
    public void The_schema_accepts_every_capability_for_a_root_workload(WorkloadCapability capability)
    {
        using var instance = JsonDocument.Parse(RootDeployment(AttributeWire(capability)));

        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(AllCapabilities))]
    public void The_schema_and_the_parser_agree_on_a_capability_without_root(WorkloadCapability capability)
    {
        var json = Deployment($$"""{ "capabilities": ["{{AttributeWire(capability)}}"] }""");
        using var instance = JsonDocument.Parse(json);

        DeploymentManifestParser.Parse(instance.RootElement, NoValidators, out var errors);
        var schemaValid = Schema.Value.Evaluate(instance.RootElement).IsValid;

        schemaValid.Should().Be(errors.Count == 0);
    }

    [Theory]
    [InlineData("SETUID")]
    [InlineData("SETGID")]
    public void A_user_switching_capability_without_root_is_refused_by_both(string wire)
    {
        using var instance = JsonDocument.Parse(Deployment($$"""{ "runAsRoot": false, "capabilities": ["{{wire}}"] }"""));

        DeploymentManifestParser.Parse(instance.RootElement, NoValidators, out var errors);

        errors.Should().ContainSingle().Which.Code.Should().Be(DeploymentValidationCodes.CapabilityRequiresRunAsRoot);
        Schema.Value.Evaluate(instance.RootElement).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("SETUID", "any user ID")]
    [InlineData("SETGID", "any group ID")]
    public void The_consent_line_of_a_user_switching_capability_says_what_the_operator_grants(string wire, string reach)
    {
        using var doc = JsonDocument.Parse(RootDeployment(wire));
        var model = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out _);
        var requirements = WorkloadPrivilegeRequirements.FromWorkload(model!.Workloads.Single(), new Dictionary<string, string>());

        var line = ConsentPrivilegeCatalog.Project(requirements, NoParameters).Single(l => l.Code == $"capability.{wire}");

        line.Severity.Should().Be(ConsentSeverity.Danger);
        line.Label.Should().Contain(reach).And.Contain("any user or group on the node");
    }
}
