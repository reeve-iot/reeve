using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintScriptApprovalGateTests
{
    private static object Node(string id, string blockTypeId, object? subCanvases = null) => subCanvases is null
        ? new { id, blockTypeId, position = new { x = 0, y = 0 }, configuration = new { } }
        : new { id, blockTypeId, position = new { x = 0, y = 0 }, configuration = new { }, subCanvases };

    private static object Canvas(params object[] nodes) => new { nodes, edges = Array.Empty<object>() };

    private static string Content(object definition, object? shadowedBy = null)
    {
        var content = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "1",
            ["exportedAtUtc"] = "2026-05-01T00:00:00+00:00",
            ["name"] = "Nested",
            ["description"] = null,
            ["definitionJson"] = JsonSerializer.Serialize(definition),
        };
        if (shadowedBy is not null)
            content["DefinitionJson"] = JsonSerializer.Serialize(shadowedBy);
        return JsonSerializer.Serialize(content);
    }

    private static IAuthorizationService MayScript()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>([PermissionCodes.WorkflowsScripting]));
        return authorization;
    }

    private static Task<BlueprintGatedContent> GateAsync(string content, bool approveScripts)
        => new BlueprintScriptGate(
                MayScript(), Substitute.For<IAuditWriter>(), DeploymentCapabilities.All,
                new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true))
            .GateContentAsync(
                new BlueprintGateRequest(Guid.NewGuid(), "nested-bp", BlueprintTrustLevel.Community, approveScripts, "blueprint-install"),
                1_000_000, isTampered: false, content, CancellationToken.None);

    public static TheoryData<string> NestedScripts() => new()
    {
        Content(Canvas(Node("loop", "ForEach", new { body = Canvas(Node("inner-script", "CSharpScript")) }))),
        Content(Canvas(Node("outer", "ForEach", new
        {
            body = Canvas(Node("middle", "If", new { then = Canvas(Node("inner-script", "csharpscript")) })),
        }))),
        Content(Canvas(Node("loop", "ForEach", new { body = new { Nodes = new[] { new { Id = "inner-script", BlockTypeId = "CSharpScript" } } } }))),
        Content(Canvas(Node("plain", "Delay")), shadowedBy: Canvas(Node("inner-script", "CSharpScript"))),
    };

    [Theory]
    [MemberData(nameof(NestedScripts))]
    public async Task A_community_blueprint_with_a_script_anywhere_in_its_canvases_needs_approval_naming_that_node(string content)
    {
        var gate = () => GateAsync(content, approveScripts: false);

        (await gate.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("inner-script");
    }

    [Theory]
    [MemberData(nameof(NestedScripts))]
    public async Task An_approved_community_blueprint_with_a_nested_script_passes_and_reports_the_script(string content)
    {
        var gated = await GateAsync(content, approveScripts: true);

        gated.HasCSharp.Should().BeTrue();
        gated.ScriptNodeIds.Should().Contain("inner-script");
    }

    [Fact]
    public async Task A_community_blueprint_whose_sub_canvases_hold_no_script_needs_no_approval()
    {
        var content = Content(Canvas(Node("loop", "ForEach", new { body = Canvas(Node("inner", "Delay")) })));

        var gated = await GateAsync(content, approveScripts: false);

        gated.HasCSharp.Should().BeFalse();
    }
}
