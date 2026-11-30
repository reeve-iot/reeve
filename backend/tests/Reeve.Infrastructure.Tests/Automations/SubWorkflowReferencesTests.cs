using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class SubWorkflowReferencesTests
{
    private static readonly Guid Renamed = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid NewId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid Kept = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    [Fact]
    public void Rewrite_points_calls_on_every_canvas_at_the_new_id_and_keeps_the_others()
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput" },
                Call("root", Renamed),
                Call("other", Kept),
                new
                {
                    id = "loop",
                    blockTypeId = "ForEach",
                    subCanvases = new Dictionary<string, object>
                    {
                        ["body"] = new { nodes = new object[] { Call("inner", Renamed) }, edges = Array.Empty<object>() },
                    },
                },
            },
            edges = Array.Empty<object>(),
        });

        var rewritten = SubWorkflowReferences.Rewrite(definition, new Dictionary<Guid, Guid> { [Renamed] = NewId });

        SubWorkflowReferences.Read(rewritten).Should().BeEquivalentTo([NewId, Kept]);
        rewritten.Should().NotContain(Renamed.ToString());
    }

    [Fact]
    public void Rewrite_returns_the_text_itself_when_nothing_it_calls_was_renamed()
    {
        var definition = JsonSerializer.Serialize(new { nodes = new object[] { Call("c", Kept) }, edges = Array.Empty<object>() });

        SubWorkflowReferences.Rewrite(definition, new Dictionary<Guid, Guid> { [Renamed] = NewId })
            .Should().BeSameAs(definition);
    }

    private static object Call(string id, Guid callee) =>
        new { id, blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } };
}
