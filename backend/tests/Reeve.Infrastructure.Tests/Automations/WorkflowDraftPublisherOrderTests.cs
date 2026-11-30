using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDraftPublisherOrderTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid C = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid Outside = Guid.Parse("dddddddd-0000-0000-0000-000000000004");

    [Fact]
    public void A_chain_given_caller_first_comes_out_callee_first()
    {
        var order = WorkflowDraftPublisher.CalleesFirst(
            [A, B, C], new Dictionary<Guid, string?> { [A] = Calls(B), [B] = Calls(C), [C] = Calls() });

        order.Should().Equal([C, B, A]);
    }

    [Fact]
    public void A_call_inside_a_sub_canvas_orders_its_callee_first()
    {
        var order = WorkflowDraftPublisher.CalleesFirst(
            [A, B], new Dictionary<Guid, string?> { [A] = CallsFromSubCanvas(B), [B] = Calls() });

        order.Should().Equal([B, A]);
    }

    [Fact]
    public void Unrelated_workflows_and_calls_outside_the_set_keep_the_given_order()
    {
        var order = WorkflowDraftPublisher.CalleesFirst(
            [B, A, C], new Dictionary<Guid, string?> { [A] = Calls(Outside), [B] = Calls(), [C] = null });

        order.Should().Equal([B, A, C]);
    }

    [Fact]
    public void A_cycle_is_answered_once_each_in_the_given_order()
    {
        var order = WorkflowDraftPublisher.CalleesFirst(
            [A, B], new Dictionary<Guid, string?> { [A] = Calls(B), [B] = Calls(A) });

        order.Should().Equal([B, A], "the walk stops at the first repeat, so it ends and names each once");
    }

    private static string Calls(params Guid[] callees) => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "start", blockTypeId = "WorkflowInput" } }
            .Concat(callees.Select((id, i) => (object)SubWorkflow($"call-{i}", id))).ToArray(),
        edges = Array.Empty<object>(),
    });

    private static string CallsFromSubCanvas(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput" },
            new
            {
                id = "loop",
                blockTypeId = "ForEach",
                subCanvases = new Dictionary<string, object>
                {
                    ["body"] = new { nodes = new object[] { SubWorkflow("inner", callee) }, edges = Array.Empty<object>() },
                },
            },
        },
        edges = Array.Empty<object>(),
    });

    private static object SubWorkflow(string id, Guid callee) =>
        new { id, blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } };
}
