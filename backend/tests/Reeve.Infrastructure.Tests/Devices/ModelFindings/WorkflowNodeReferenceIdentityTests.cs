using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class WorkflowNodeReferenceIdentityTests
{
    private static readonly Guid WorkflowId = Guid.NewGuid();

    private static object Node(string id, string block, Guid device, string key, Dictionary<string, object>? sub = null) =>
        new { id, blockTypeId = block, configuration = new { Device = device.ToString(), DeviceId = device.ToString(), CanonicalCapabilityKey = key }, subCanvases = sub };

    private static object Canvas(params object[] nodes) => new { nodes, edges = Array.Empty<object>() };

    private static IReadOnlyList<DeviceReference> Read(object definition) =>
        WorkflowReferenceDefinitionReader.Read(WorkflowId, JsonSerializer.Serialize(definition));

    [Fact]
    public void Nodes_that_share_an_id_on_different_canvases_keep_distinct_references()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var definition = Canvas(
            Node("step", "GetDeviceBoolProperty", first, "light.isOn"),
            Node("box", "If", Guid.Empty, "none", new()
            {
                ["then"] = Canvas(Node("step", "SetDeviceState", second, "light.isOn")),
                ["else"] = Canvas(Node("step", "SetDeviceState", third, "light.isOn")),
            }));

        var references = Read(definition).Where(reference => reference.Kind != DeviceReferenceKind.Device && reference.CapabilityKey == "light.isOn").ToList();

        references.Select(reference => reference.Reference).Should().OnlyHaveUniqueItems();
        references.Where(reference => reference.DeviceId == second || reference.DeviceId == third).Should().NotBeEmpty().And.OnlyContain(reference => reference.Kind == DeviceReferenceKind.Write);
        references.Select(reference => reference.DeviceId).Should().BeEquivalentTo([first, second, third]);
    }

    private static string ReferenceAt(string leafId, string key, params (string Container, string Branch)[] path)
    {
        object canvas = Canvas(Node(leafId, "SetDeviceState", Guid.NewGuid(), key));
        foreach (var (container, branch) in path.Reverse())
            canvas = Canvas(Node(container, "If", Guid.Empty, "none", new() { [branch] = canvas }));
        return Read(canvas).Single(reference => reference.CapabilityKey == key).Reference;
    }

    public static TheoryData<(string, string, (string, string)[]), (string, string, (string, string)[])> Imitations => new()
    {
        { ("n", "light.isOn", [("a>b/c", "d")]), ("n", "light.isOn", [("a", "b"), ("c", "d")]) },
        { ("n", "light.isOn", [("a", "b/c>d")]), ("n", "light.isOn", [("a", "b"), ("c", "d")]) },
        { ("n", "light.isOn", [("a", "b"), ("cx", "d")]), ("n", "light.isOn", [("a", "bc"), ("x", "d")]) },
        { ("n", "k#x>y", []), ("n", "k", [("x", "y")]) },
        { ("a:b", "k", []), ("a", "b:k", []) },
        { ("n", "k%3Ax", []), ("n", "k:x", []) },
    };

    [Theory]
    [MemberData(nameof(Imitations))]
    public void Two_different_nodes_never_share_a_reference(
        (string Leaf, string Key, (string, string)[] Path) first, (string Leaf, string Key, (string, string)[] Path) second)
    {
        ReferenceAt(first.Leaf, first.Key, first.Path).Should().NotBe(ReferenceAt(second.Leaf, second.Key, second.Path));
    }

    [Fact]
    public void A_root_node_keeps_the_reference_it_had_before_canvas_paths()
    {
        ReferenceAt("step", "switch.channels[2].isOn").Should().Be("node:step:switch.channels[2].isOn");
    }

    [Fact]
    public void A_node_with_a_device_and_no_key_still_holds_the_device()
    {
        var device = Guid.NewGuid();
        var definition = Canvas(new { id = "step", blockTypeId = "SetDeviceState", configuration = new { DeviceId = device.ToString() } });

        var references = Read(definition);

        var reference = references.Should().ContainSingle().Subject;
        reference.Kind.Should().Be(DeviceReferenceKind.Device);
        reference.DeviceId.Should().Be(device);
        reference.CapabilityKey.Should().BeNull();
    }

    [Fact]
    public void A_retired_device_raises_device_replaced_on_a_node_with_no_key()
    {
        var device = Guid.NewGuid();
        var definition = Canvas(new { id = "step", blockTypeId = "SetDeviceState", configuration = new { DeviceId = device.ToString() } });

        var evaluation = DeviceModelRevalidator.EvaluateReferences(
            new DeviceModelScanInput([], new Dictionary<ChannelRenumberKey, int?>(), new DeviceRetirement(true)),
            Read(definition), RevalidationMode.Structural, ScanScope.Complete);

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
    }
}
