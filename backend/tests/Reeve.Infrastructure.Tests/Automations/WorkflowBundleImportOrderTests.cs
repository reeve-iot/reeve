using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBundleImportOrderTests
{
    private static readonly Guid IdA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid IdB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");

    private static string Calling(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } } },
    });

    private static string Mentioning(Guid sibling) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "note", blockTypeId = "SendNotification", configuration = new { Message = $"see {sibling}" } } },
    });

    private static IReadOnlyList<string> Order(string definitionOfA, string definitionOfB)
    {
        var manifest = new BundleManifest("1.0", "Bundle", null, null, null, DateTimeOffset.UtcNow, [],
            [new BundleManifestItem("a", "A", null, IdA), new BundleManifestItem("b", "B", null, IdB)], []);
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = new("1.0", DateTimeOffset.UtcNow, "A", null, definitionOfA, null, null),
            ["b"] = new("1.0", DateTimeOffset.UtcNow, "B", null, definitionOfB, null, null),
        };
        return WorkflowBundleService.CalleesFirst(manifest, workflows, new Dictionary<string, Guid> { ["a"] = IdA, ["b"] = IdB });
    }

    [Fact]
    public void A_caller_comes_after_the_callee_its_sub_workflow_node_names()
    {
        Order(Calling(IdB), "{\"nodes\":[]}").Should().Equal("b", "a");
    }

    [Fact]
    public void Two_workflows_that_call_each_other_are_both_ordered_in_the_manifests_order()
    {
        Order(Calling(IdB), Calling(IdA)).Should().Equal("b", "a");
    }

    [Fact]
    public void A_workflow_that_calls_itself_is_ordered_once()
    {
        Order(Calling(IdA), "{\"nodes\":[]}").Should().Equal("a", "b");
    }

    [Fact]
    public void A_mention_of_a_sibling_id_in_text_is_not_a_call()
    {
        Order(Mentioning(IdB), "{\"nodes\":[]}").Should().Equal("a", "b");
    }
}
