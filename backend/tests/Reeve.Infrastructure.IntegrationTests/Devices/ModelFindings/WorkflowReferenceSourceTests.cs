using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Microsoft.EntityFrameworkCore;
using ReeveWorkflow.Core.Model;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowReferenceSourceTests
{
    [Fact]
    public async Task Workflow_context_query_reads_the_current_version_target()
    {
        var dbName = $"{nameof(Workflow_context_query_reads_the_current_version_target)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var definition = """
        {"nodes":[{"id":"read","blockTypeId":"GetDeviceNumberProperty","configuration":{"Device":"DEVICE_ID","CanonicalCapabilityKey":"sensor.temperature"}}],"edges":[]}
        """.Replace("DEVICE_ID", deviceId.ToString(), StringComparison.Ordinal);
        var workflow = SeededWorkflow.New(workflowId, "References device", null, definition, null, null, true, creatorId,
            DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var workflowDb = db.WorkflowStore();
        var historicalDefinition = definition.Replace("sensor.temperature", "sensor.humidity", StringComparison.Ordinal);
        workflowDb.WorkflowVersions.Add(new WorkflowVersion(Guid.NewGuid(), workflowId, 2, historicalDefinition,
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(), creatorId, DateTimeOffset.UtcNow,
            isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow));
        await workflowDb.SaveChangesAsync();

        var references = await new WorkflowReferenceSource(db, db.WorkflowStore()).ReadForDeviceAsync(deviceId, CancellationToken.None);

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.ObjectId == workflowId && reference.CapabilityKey == "sensor.temperature");
        references.Should().NotContain(reference => reference.CapabilityKey == "sensor.humidity");
    }

    [Fact]
    public async Task Overlong_user_node_ids_keep_a_bounded_stable_reference()
    {
        var dbName = $"{nameof(Overlong_user_node_ids_keep_a_bounded_stable_reference)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var nodeId = new string('n', 600);
        var definition = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new[] { new { id = nodeId, blockTypeId = "GetDeviceNumberProperty", configuration = new { Device = deviceId.ToString(), CanonicalCapabilityKey = "sensor.temperature" } } },
            edges = Array.Empty<object>(),
        });
        await db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "Long node", null, definition, null, null, true, creatorId,
            DateTimeOffset.UtcNow));

        var source = new WorkflowReferenceSource(db, db.WorkflowStore());
        var first = await source.ReadForObjectsAsync([workflowId], CancellationToken.None);
        var again = await source.ReadForObjectsAsync([workflowId], CancellationToken.None);

        first.Should().ContainSingle();
        first[0].Reference.Length.Should().BeLessThanOrEqualTo(256);
        first[0].Reference.Should().Be(again[0].Reference);
    }

    [Fact]
    public async Task Same_node_id_on_two_canvases_keeps_each_devices_reference_and_a_write()
    {
        var dbName = $"{nameof(Same_node_id_on_two_canvases_keeps_each_devices_reference_and_a_write)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var workflowId = Guid.NewGuid();
        var reader = Guid.NewGuid();
        var writer = Guid.NewGuid();
        object Step(string block, Guid device) => new { id = "step", blockTypeId = block, configuration = new { Device = device.ToString(), DeviceId = device.ToString(), CanonicalCapabilityKey = "light.isOn" } };
        var definition = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                Step("GetDeviceBoolProperty", reader),
                new { id = "box", blockTypeId = "If", subCanvases = new Dictionary<string, object> { ["then"] = new { nodes = new[] { Step("SetDeviceState", writer) }, edges = Array.Empty<object>() } } },
            },
            edges = Array.Empty<object>(),
        });
        await db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "Twin ids", null, definition, null, null, true, creatorId, DateTimeOffset.UtcNow));

        var source = new WorkflowReferenceSource(db, db.WorkflowStore());
        var all = await source.ReadForObjectsAsync([workflowId], CancellationToken.None);
        var forWriter = await source.ReadForDeviceAsync(writer, CancellationToken.None);

        all.Select(reference => reference.DeviceId).Should().BeEquivalentTo([reader, writer]);
        forWriter.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public async Task A_set_property_literal_target_in_the_current_version_is_a_write_of_its_key()
    {
        var dbName = $"{nameof(A_set_property_literal_target_in_the_current_version_is_a_write_of_its_key)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(dbName);
        var creatorId = Guid.NewGuid();
        await db.SeedUserAsync(creatorId);
        var deviceId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        object Literal(object value) => new { type = "literal", literalValue = value };
        var definition = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "set", blockTypeId = "SetProperty", typeArguments = new { T = "Boolean" } },
            },
            edges = new object[]
            {
                new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "set", mappings = new Dictionary<string, object>
                {
                    ["Target"] = Literal(new { deviceId = deviceId.ToString("D"), key = "light.isOn" }),
                    ["Value"] = Literal(true),
                } },
            },
        });
        await db.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "Sets a property", null, definition, null, null, true, creatorId, DateTimeOffset.UtcNow));

        var source = new WorkflowReferenceSource(db, db.WorkflowStore());
        var forDevice = await source.ReadForDeviceAsync(deviceId, CancellationToken.None);
        var forObject = await source.ReadForObjectsAsync([workflowId], CancellationToken.None);

        var reference = forDevice.Should().ContainSingle().Subject;
        reference.ObjectId.Should().Be(workflowId);
        reference.Reference.Should().Be("node:set:light.isOn");
        reference.CapabilityKey.Should().Be("light.isOn");
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
        forObject.Select(item => item.Reference).Should().Equal(reference.Reference);
    }
}
