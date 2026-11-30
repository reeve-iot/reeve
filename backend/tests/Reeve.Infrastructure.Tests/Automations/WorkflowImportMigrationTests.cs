using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using Xunit;
using LibraryValidation = ReeveWorkflow.Abstractions.WorkflowImportValidationResult;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowImportMigrationTests
{
    private const string Device = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string Local = "9a6b8c1d-0000-4000-8000-000000000001";
    private const string Other = "9a6b8c1d-0000-4000-8000-000000000002";

    private static readonly string WithLiteralTarget = $$$$"""
        {"nodes":[{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
                  {"id":"set","blockTypeId":"SetProperty","position":{"x":1,"y":1},"configuration":{},"typeArguments":{"T":"Boolean"}}],
         "edges":[{"id":"e","sourceNodeId":"__workflow_input__","targetNodeId":"set","mappings":{
           "Target":{"type":"literal","literalValue":{"deviceId":"{{{{Device}}}}","key":"light.isOn"}},
           "Value":{"type":"literal","literalValue":true}}}]}
        """;

    private static readonly string Received = """{"nodes":[{"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}}],"edges":[]}""";

    private static LibraryValidation Answer(
        string definition, IReadOnlyDictionary<string, IReadOnlyCollection<string>>? references = null,
        string[]? missingBlocks = null, string[]? missingWorkflows = null, string? inputs = null, string? outputs = null) =>
        new(missingBlocks ?? [], references ?? new Dictionary<string, IReadOnlyCollection<string>>(), missingWorkflows ?? [],
            definition, inputs, outputs, []);

    private static IWorkflowCatalog Catalog(params LibraryValidation[] answers)
    {
        var catalog = Substitute.For<IWorkflowCatalog>();
        catalog.ValidateWorkflowImportAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(answers[0], answers[1..]);
        return catalog;
    }

    [Fact]
    public async Task A_document_admission_refuses_reaches_no_validate()
    {
        var catalog = Catalog(Answer(Received));

        var act = () => new WorkflowImportMigration(catalog).MigrateAsync("{not json", null, null, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWorkflowDefinitionException>();
        catalog.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_first_validate_reads_the_texts_as_received_and_its_refusal_refuses_the_import()
    {
        var catalog = Substitute.For<IWorkflowCatalog>();
        catalog.ValidateWorkflowImportAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkflowDoesNotCompileException([new CompilationDiagnostic("port-type-unregistered", "DeviceCapability is not registered.")]));

        var act = () => new WorkflowImportMigration(catalog).MigrateAsync(Received, "[]", null, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        await catalog.Received(1).ValidateWorkflowImportAsync(Received, "[]", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_unmapped_ids_are_the_device_and_room_groups_and_the_property_literals_less_the_mapping()
    {
        var references = new Dictionary<string, IReadOnlyCollection<string>>
        {
            ["Device"] = [Other],
            ["LightDevice?"] = ["b1"],
            ["SwitchDevice"] = ["b2"],
            ["Room"] = ["r1"],
            ["Room?"] = ["r2"],
            ["Scene"] = ["s1"],
            ["UnknownDevice"] = ["u1"],
        };
        var catalog = Catalog(Answer(WithLiteralTarget, references), Answer(Received));

        var result = await new WorkflowImportMigration(catalog).MigrateAsync(
            Received, null, null, new Dictionary<string, string> { [Other] = Local }, new Dictionary<string, string> { ["r2"] = "r9" },
            CancellationToken.None);

        result.UnmappedDeviceIds.Should().BeEquivalentTo(["b1", "b2", Device]);
        result.UnmappedRoomIds.Should().BeEquivalentTo(["r1"]);
    }

    [Fact]
    public async Task The_second_validates_refusal_refuses_the_import()
    {
        var catalog = Substitute.For<IWorkflowCatalog>();
        catalog.ValidateWorkflowImportAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => Answer(WithLiteralTarget),
                _ => throw new WorkflowDoesNotCompileException([new CompilationDiagnostic("wire-port-unknown", "No such port.")]));

        var act = () => new WorkflowImportMigration(catalog).MigrateAsync(Received, null, null, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        catalog.ReceivedCalls().Should().HaveCount(2);
    }

    [Fact]
    public async Task The_texts_to_store_and_the_missing_ids_are_the_second_validates()
    {
        var stored = Received.Replace("[]}", "[] }");
        var catalog = Catalog(
            Answer(WithLiteralTarget, missingBlocks: ["OldBlock"], missingWorkflows: ["w0"]),
            Answer(stored, missingBlocks: ["PluginBlock"], missingWorkflows: ["w1"], inputs: "[ ]", outputs: "[  ]"));

        var result = await new WorkflowImportMigration(catalog).MigrateAsync(Received, null, null, null, null, CancellationToken.None);

        result.DefinitionJson.Should().Be(stored);
        result.InputParametersJson.Should().Be("[ ]");
        result.OutputParametersJson.Should().Be("[  ]");
        result.MissingBlockTypeIds.Should().Equal("PluginBlock");
        result.MissingWorkflowIds.Should().Equal("w1");
    }
}
