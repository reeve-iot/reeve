using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class AutomationInputReferenceSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Parameters = """[{"name":"lamp","displayName":"Lamp","type":"Device","isRequired":true}]""";

    private static string Definition(string key) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput" },
            new { id = "set", blockTypeId = "SetDeviceState", configuration = new { CanonicalCapabilityKey = key } },
        },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set", mappings = new[] { new { sourceOutput = "lamp", targetInput = "DeviceId" } } } },
    });

    [Fact]
    public async Task The_device_query_reads_the_binding_against_the_current_version_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_device_query_reads_the_binding_against_the_current_version_only)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var lamp = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, new DeviceSource(pluginId, "source-a", "Light", "test", Now), Now);
        var other = new LogicalDevice(Guid.NewGuid(), "Light", "Other", null, new DeviceSource(pluginId, "source-b", "Light", "test", Now), Now);
        db.LogicalDevices.AddRange(lamp, other);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wired", null, Definition("light.brightness"), Parameters, null, true, userId, Now);
        await db.SeedWorkflowAsync(workflow);
        var workflowDb = db.WorkflowStore();
        workflowDb.WorkflowVersions.Add(new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, Definition("light.isOn"), Parameters, null, userId, Now,
            isPublished: false));
        await workflowDb.SaveChangesAsync();
        var bound = new Automation(Guid.NewGuid(), "Bound", null, workflow.Id, JsonSerializer.Serialize(new { lamp = lamp.Id }), true, false, userId, Now);
        var elsewhere = new Automation(Guid.NewGuid(), "Elsewhere", null, workflow.Id, JsonSerializer.Serialize(new { lamp = other.Id }), true, false, userId, Now);
        db.Automations.AddRange(bound, elsewhere);
        await db.SaveChangesAsync();

        var references = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForDeviceAsync(lamp.Id, CancellationToken.None);

        references.Should().NotBeEmpty().And.OnlyContain(reference => reference.ObjectId == bound.Id && reference.DeviceId == lamp.Id);
        references.Should().Contain(reference => reference.Kind == DeviceReferenceKind.Device);
        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.brightness").Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public async Task The_object_query_reads_one_automation_and_nothing_for_a_workflow_without_a_current_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_object_query_reads_one_automation_and_nothing_for_a_workflow_without_a_current_version)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wired", null, Definition("light.isOn"), Parameters, null, true, userId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Bound", null, workflow.Id, JsonSerializer.Serialize(new { lamp = Guid.NewGuid() }), true, false, userId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var source = new AutomationInputReferenceSource(db, db.WorkflowStore());

        (await source.ReadForObjectsAsync([automation.Id], CancellationToken.None)).Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
        (await source.ReadForObjectsAsync([Guid.NewGuid()], CancellationToken.None)).Should().BeEmpty();
    }

    private const string PropertyParameters = """[{"name":"light","displayName":"Light","type":"Property<Boolean>","isRequired":true}]""";

    private static string PropertyDefinition() => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "set", blockTypeId = "SetProperty" } },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set", mappings = new[] { new { sourceOutput = "light", targetInput = "Target" } } } },
    });

    private static async Task<(LogicalDevice Lamp, Automation Automation)> SeedPropertyBindingAsync(ReeveDbContext db, string key)
    {
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var lamp = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, new DeviceSource(pluginId, "source-a", "Light", "test", Now), Now);
        db.LogicalDevices.Add(lamp);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wired", null, PropertyDefinition(), PropertyParameters, null, true, userId, Now);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Bound", null, workflow.Id,
            JsonSerializer.Serialize(new { light = new { deviceId = lamp.Id.ToString("D"), key } }), true, false, userId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return (lamp, automation);
    }

    [Fact]
    public async Task A_property_binding_with_a_vendor_key_is_found_by_the_device_query_so_the_device_is_kept()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_property_binding_with_a_vendor_key_is_found_by_the_device_query_so_the_device_is_kept)}-{Guid.NewGuid():N}");
        var (lamp, automation) = await SeedPropertyBindingAsync(db, "state_l1");

        var references = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForDeviceAsync(lamp.Id, CancellationToken.None);

        var reference = references.Should().ContainSingle().Subject;
        reference.ObjectId.Should().Be(automation.Id);
        reference.Kind.Should().Be(DeviceReferenceKind.Device);
        reference.CapabilityKey.Should().BeNull();
    }

    [Fact]
    public async Task A_property_binding_wired_into_a_set_property_target_is_a_write_of_its_key()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_property_binding_wired_into_a_set_property_target_is_a_write_of_its_key)}-{Guid.NewGuid():N}");
        var (lamp, automation) = await SeedPropertyBindingAsync(db, "light.isOn");

        var references = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForObjectsAsync([automation.Id], CancellationToken.None);

        var reference = references.Should().ContainSingle().Subject;
        reference.DeviceId.Should().Be(lamp.Id);
        reference.CapabilityKey.Should().Be("light.isOn");
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
        reference.Reference.Should().Be("input:light:light.isOn");
    }

    [Fact]
    public async Task The_retired_device_id_and_key_text_binds_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_retired_device_id_and_key_text_binds_nothing)}-{Guid.NewGuid():N}");
        var (lamp, automation) = await SeedPropertyBindingAsync(db, "light.isOn");
        db.Automations.Remove(automation);
        var text = new Automation(Guid.NewGuid(), "Text", null, automation.WorkflowId,
            JsonSerializer.Serialize(new { light = $"{lamp.Id}:light.isOn" }), true, false, automation.CreatedByUserId, Now);
        db.Automations.Add(text);
        await db.SaveChangesAsync();

        (await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForDeviceAsync(lamp.Id, CancellationToken.None)).Should().BeEmpty();
    }
}
