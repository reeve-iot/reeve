using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowVersionManifestBuilderTests
{
    private static string Def(params (string nodeId, string? childWorkflowId)[] subWorkflowNodes)
    {
        var nodes = new List<object>
        {
            new { Id = "__workflow_input__", BlockTypeId = "WorkflowInput" }
        };
        foreach (var (nodeId, childId) in subWorkflowNodes)
        {
            nodes.Add(childId == null
                ? new { Id = nodeId, BlockTypeId = "SubWorkflow" }
                : (object)new { Id = nodeId, BlockTypeId = "SubWorkflow", Configuration = new { WorkflowId = childId } });
        }
        return JsonSerializer.Serialize(new { Nodes = nodes });
    }

    [Fact]
    public async Task BuildAsync_pins_root_and_transitive_static_children()
    {
        var root = Guid.NewGuid();
        var rootVer = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childAVer = Guid.NewGuid();
        var grandchild = Guid.NewGuid();
        var grandchildVer = Guid.NewGuid();

        var defs = new Dictionary<Guid, (Guid VersionId, string DefinitionJson)>
        {
            [childA] = (childAVer, Def(("sub2", grandchild.ToString()))),
            [grandchild] = (grandchildVer, Def()),
        };

        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            root, rootVer, Def(("sub1", childA.ToString())),
            (id, _) => Task.FromResult(defs.TryGetValue(id, out var v) ? v : ((Guid, string)?)null),
            CancellationToken.None);

        manifest.Should().HaveCount(3);
        manifest[root].Should().Be(rootVer);
        manifest[childA].Should().Be(childAVer);
        manifest[grandchild].Should().Be(grandchildVer);
    }

    [Fact]
    public async Task BuildAsync_collapses_cycles_and_diamonds_to_one_entry_each()
    {
        var a = Guid.NewGuid(); var aVer = Guid.NewGuid();
        var b = Guid.NewGuid(); var bVer = Guid.NewGuid();

        var defs = new Dictionary<Guid, (Guid, string)>
        {
            [b] = (bVer, Def(("back", a.ToString()))),
        };

        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            a, aVer, Def(("toB", b.ToString())),
            (id, _) => Task.FromResult(defs.TryGetValue(id, out var v) ? v : ((Guid, string)?)null),
            CancellationToken.None);

        manifest.Should().HaveCount(2);
        manifest[a].Should().Be(aVer);
        manifest[b].Should().Be(bVer);
    }

    [Fact]
    public async Task BuildAsync_omits_child_with_no_published_version()
    {
        var root = Guid.NewGuid(); var rootVer = Guid.NewGuid();
        var missing = Guid.NewGuid();

        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            root, rootVer, Def(("sub1", missing.ToString())),
            (_, _) => Task.FromResult(((Guid, string)?)null),
            CancellationToken.None);

        manifest.Should().ContainKey(root);
        manifest.Should().NotContainKey(missing);
    }

    [Fact]
    public async Task BuildAsync_discovers_lowercase_blocktype_subworkflow_child()
    {
        var root = Guid.NewGuid(); var rootVer = Guid.NewGuid();
        var child = Guid.NewGuid(); var childVer = Guid.NewGuid();

        var rootDef = JsonSerializer.Serialize(new
        {
            Nodes = new object[]
            {
                new { Id = "__workflow_input__", BlockTypeId = "WorkflowInput" },
                new { Id = "sub", BlockTypeId = "subworkflow", Configuration = new { WorkflowId = child.ToString() } }
            }
        });

        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            root, rootVer, rootDef,
            (id, _) => Task.FromResult(id == child
                ? (childVer, Def()) as (Guid, string)?
                : null),
            CancellationToken.None);

        manifest.Should().HaveCount(2);
        manifest[root].Should().Be(rootVer);
        manifest[child].Should().Be(childVer);
    }

    [Fact]
    public async Task BuildAsync_fetches_unpublished_child_exactly_once_even_when_referenced_twice()
    {
        var root = Guid.NewGuid(); var rootVer = Guid.NewGuid();
        var missing = Guid.NewGuid();

        var rootDef = JsonSerializer.Serialize(new
        {
            Nodes = new object[]
            {
                new { Id = "__workflow_input__", BlockTypeId = "WorkflowInput" },
                new { Id = "sub1", BlockTypeId = "SubWorkflow", Configuration = new { WorkflowId = missing.ToString() } },
                new { Id = "sub2", BlockTypeId = "SubWorkflow", Configuration = new { WorkflowId = missing.ToString() } }
            }
        });

        var fetchCount = 0;
        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            root, rootVer, rootDef,
            (_, _) => { fetchCount++; return Task.FromResult(((Guid, string)?)null); },
            CancellationToken.None);

        fetchCount.Should().Be(1, "unpublished child must be fetched exactly once even when referenced multiple times");
        manifest.Should().ContainKey(root);
        manifest.Should().NotContainKey(missing);
    }

    [Fact]
    public async Task BuildAsync_discovers_subworkflow_nested_inside_sub_canvas()
    {
        var root = Guid.NewGuid(); var rootVer = Guid.NewGuid();
        var child = Guid.NewGuid(); var childVer = Guid.NewGuid();

        var rootDef = JsonSerializer.Serialize(new
        {
            Nodes = new object[]
            {
                new { Id = "__workflow_input__", BlockTypeId = "WorkflowInput" },
                new
                {
                    Id = "ifelse", BlockTypeId = "IfElse",
                    SubCanvases = new Dictionary<string, object>
                    {
                        ["then"] = new
                        {
                            Nodes = new object[]
                            {
                                new { Id = "sub", BlockTypeId = "SubWorkflow",
                                      Configuration = new { WorkflowId = child.ToString() } }
                            }
                        }
                    }
                }
            }
        });

        var manifest = await WorkflowVersionManifestBuilder.BuildAsync(
            root, rootVer, rootDef,
            (id, _) => Task.FromResult(id == child
                ? (childVer, Def()) as (Guid, string)?
                : null),
            CancellationToken.None);

        manifest.Should().HaveCount(2);
        manifest[root].Should().Be(rootVer);
        manifest[child].Should().Be(childVer);
    }
}
