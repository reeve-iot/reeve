using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class RetiredBlockPurgeHoldTests
{
    private static readonly Guid Lamp = Guid.NewGuid();
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.UtcNow;
    private static readonly DateTimeOffset RetiredLongAgo = Cutoff.AddDays(-400);

    public static TheoryData<string, string, string> RetiredBlocks => new()
    {
        { "SetDeviceState", "DeviceId", "light.isOn" },
        { "GetDeviceBoolProperty", "Device", "light.isOn" },
        { "GetDeviceStringProperty", "Device", "light.isOn" },
        { "GetDeviceIntProperty", "Device", "light.isOn" },
        { "GetDeviceNumberProperty", "Device", "light.isOn" },
        { "SetDeviceState", "DeviceId", "foo.bar" },
        { "GetDeviceBoolProperty", "Device", "foo.bar" },
    };

    [Theory]
    [MemberData(nameof(RetiredBlocks))]
    public void A_node_of_an_unregistered_block_still_keeps_its_device_from_the_purge(string block, string devicePort, string key)
    {
        Registered().Should().NotContain(block);

        var configuration = new Dictionary<string, string> { [devicePort] = Lamp.ToString(), ["CanonicalCapabilityKey"] = key };
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new[] { new { id = "step", blockTypeId = block, configuration } },
            edges = Array.Empty<object>(),
        });

        var references = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), definition);

        references.Should().Contain(reference => reference.DeviceId == Lamp);
        var kept = references.Any(RetiredDeviceReferences.Keeps);
        RetiredDevicePurgeEligibility.CanPurge(true, RetiredLongAgo, Cutoff, kept, false).Should().BeFalse();
    }

    [Fact]
    public void A_node_with_no_device_does_not_keep_one()
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new[] { new { id = "step", blockTypeId = "SetDeviceState", configuration = new Dictionary<string, string>() } },
            edges = Array.Empty<object>(),
        });

        var kept = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), definition).Any(RetiredDeviceReferences.Keeps);

        RetiredDevicePurgeEligibility.CanPurge(true, RetiredLongAgo, Cutoff, kept, false).Should().BeTrue();
    }

    private static object TargetMapping(string key) => new Dictionary<string, object>
    {
        ["Target"] = new { type = "literal", literalValue = new { deviceId = Lamp.ToString("D"), key } },
    };

    [Theory]
    [InlineData("SetProperty", "light.isOn")]
    [InlineData("GetProperty", "light.brightness")]
    [InlineData("WaitForProperty", "light.isOn")]
    [InlineData("SetProperty", "foo.bar")]
    public void A_property_blocks_literal_target_keeps_its_device_from_the_purge(string block, string key)
    {
        Registered().Should().Contain(block);
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "__workflow_input__", blockTypeId = "WorkflowInput" }, new { id = "step", blockTypeId = block } },
            edges = new object[] { new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "step", mappings = TargetMapping(key) } },
        });

        var kept = WorkflowReferenceDefinitionReader.Read(Guid.NewGuid(), definition).Any(RetiredDeviceReferences.Keeps);

        RetiredDevicePurgeEligibility.CanPurge(true, RetiredLongAgo, Cutoff, kept, false).Should().BeFalse();
    }

    [Fact]
    public void A_sub_workflow_literal_target_keeps_its_device_from_the_purge_though_the_child_has_no_version()
    {
        var caller = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = Guid.NewGuid().ToString() } },
            },
            edges = new object[] { new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "call", mappings = TargetMapping("light.isOn") } },
        });

        var references = SubWorkflowArgumentReferences.Read(WorkflowVersionView.Read(Guid.NewGuid(), caller)!, _ => null,
            new Dictionary<Guid, string> { [Lamp] = "Light" });

        RetiredDevicePurgeEligibility.CanPurge(true, RetiredLongAgo, Cutoff, references.Any(RetiredDeviceReferences.Keeps), false).Should().BeFalse();
    }

    private static IEnumerable<string> Registered() =>
        new BuiltInWorkflowBlocks(DeploymentCapabilities.All)
            .GetWorkflowBlockFactories().Select(factory => factory.BlockTypeId);
}
