using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class SubWorkflowCallerReferencesTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Parameters = """[{"name":"Lamp","displayName":"Lamp","type":"Device","isRequired":true}]""";
    private const string Channel3 = "switch.channels[3].isOn";

    private static string Sets(string key) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput" },
            new { id = "set", blockTypeId = "SetDeviceState", configuration = new { CanonicalCapabilityKey = key } },
        },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set", mappings = new[] { new { sourceOutput = "Lamp", targetInput = "DeviceId" } } } },
    });

    private static string Calls(Guid callee, object? arguments = null)
    {
        var configuration = (arguments is null ? new Dictionary<string, object>() : JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value));
        configuration["WorkflowId"] = callee.ToString();
        return JsonSerializer.Serialize(new { nodes = new object[] { new { id = "call", blockTypeId = "SubWorkflow", configuration } }, edges = Array.Empty<object>() });
    }

    private static string HandsOn(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput" },
            new { id = "go", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "go", mappings = new[] { new { sourceOutput = "Lamp", targetInput = "Lamp" } } } },
    });

    private sealed record Seed(Reeve.Infrastructure.Persistence.ReeveDbContext Db, Guid UserId, LogicalDevice Lamp);

    private static async Task<Seed> SeedAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync($"{name}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var lamp = new LogicalDevice(Guid.NewGuid(), "Switch", "Lamp", null, new DeviceSource(pluginId, "source-a", "Switch", "test", Now), Now);
        db.LogicalDevices.Add(lamp);
        await db.SaveChangesAsync();
        return new Seed(db, userId, lamp);
    }

    private static async Task<Guid> WorkflowAsync(Seed seed, string name, string definition, Guid? withId = null, string? parameters = null)
    {
        var id = withId ?? Guid.NewGuid();
        await seed.Db.SeedWorkflowAsync(SeededWorkflow.New(id, name, null, definition, parameters ?? Parameters, null, true, seed.UserId, Now));
        return id;
    }

    [Fact]
    public async Task A_literal_device_passed_to_a_child_is_read_for_the_device_and_for_the_caller_against_the_childs_current_version()
    {
        var seed = await SeedAsync(nameof(A_literal_device_passed_to_a_child_is_read_for_the_device_and_for_the_caller_against_the_childs_current_version));
        await using var db = seed.Db;
        var child = await WorkflowAsync(seed, "Child", Sets(Channel3));
        var caller = await WorkflowAsync(seed, "Caller", Calls(child, new { Lamp = seed.Lamp.Id.ToString() }));
        var workflowDb = db.WorkflowStore();
        workflowDb.WorkflowVersions.Add(new WorkflowVersion(Guid.NewGuid(), child, 2, Sets("switch.channels[7].isOn"), Parameters, null, seed.UserId, Now, isPublished: false));
        await workflowDb.SaveChangesAsync();
        var source = new WorkflowReferenceSource(db, workflowDb);

        var forDevice = await source.ReadForDeviceAsync(seed.Lamp.Id, CancellationToken.None);
        var forObject = await source.ReadForObjectsAsync([caller], CancellationToken.None);

        forDevice.Select(r => r.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
        forDevice.Should().NotBeEmpty().And.OnlyContain(r => r.ObjectId == caller);
        forObject.Select(r => r.Reference).Should().BeEquivalentTo(forDevice.Select(r => r.Reference));
        (await source.ReadForObjectsAsync([child], CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_literal_device_reaches_a_block_in_a_grandchild_through_the_stored_chain()
    {
        var seed = await SeedAsync(nameof(A_literal_device_reaches_a_block_in_a_grandchild_through_the_stored_chain));
        await using var db = seed.Db;
        var grandchild = await WorkflowAsync(seed, "Grandchild", Sets(Channel3));
        var child = await WorkflowAsync(seed, "Child", HandsOn(grandchild));
        var caller = await WorkflowAsync(seed, "Caller", Calls(child, new { Lamp = seed.Lamp.Id.ToString() }));

        var references = await new WorkflowReferenceSource(db, db.WorkflowStore()).ReadForObjectsAsync([caller], CancellationToken.None);

        references.Select(r => r.Reference).Should().BeEquivalentTo(["node:call:input:Lamp", $"node:call:input:Lamp:{Channel3}"]);
    }

    [Fact]
    public async Task The_callers_of_a_workflow_are_found_through_other_workflows_and_a_cycle_ends()
    {
        var seed = await SeedAsync(nameof(The_callers_of_a_workflow_are_found_through_other_workflows_and_a_cycle_ends));
        await using var db = seed.Db;
        var topId = Guid.NewGuid();
        var leaf = await WorkflowAsync(seed, "Leaf", Calls(topId));
        var middle = await WorkflowAsync(seed, "Middle", Calls(leaf));
        await WorkflowAsync(seed, "Top", Calls(middle), topId);
        var unrelated = await WorkflowAsync(seed, "Unrelated", Sets(Channel3));

        var callers = await CurrentWorkflowVersions.CallersOfAsync(db.WorkflowStore(), leaf, CancellationToken.None);

        callers.Should().BeEquivalentTo([middle, topId]);
        callers.Should().NotContain(unrelated).And.NotContain(leaf);
    }

    [Fact]
    public async Task Callers_are_found_up_to_the_engines_call_depth_and_no_further()
    {
        var seed = await SeedAsync(nameof(Callers_are_found_up_to_the_engines_call_depth_and_no_further));
        await using var db = seed.Db;
        var depth = WorkflowRunAdmission.MaxWorkflowCallDepth;
        var chain = new List<Guid> { await WorkflowAsync(seed, "w0", Sets(Channel3)) };
        for (var i = 1; i <= depth + 1; i++) chain.Add(await WorkflowAsync(seed, $"w{i}", Calls(chain[i - 1])));

        var callers = await CurrentWorkflowVersions.CallersOfAsync(db.WorkflowStore(), chain[0], CancellationToken.None);

        callers.Should().BeEquivalentTo(chain.Skip(1).Take(depth));
    }

    [Fact]
    public async Task A_workflow_that_only_names_the_id_in_a_wired_workflow_id_is_not_a_caller()
    {
        var seed = await SeedAsync(nameof(A_workflow_that_only_names_the_id_in_a_wired_workflow_id_is_not_a_caller));
        await using var db = seed.Db;
        var leaf = await WorkflowAsync(seed, "Leaf", Sets(Channel3));
        var wired = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = leaf.ToString() } } },
            edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "call", mappings = new[] { new { sourceOutput = "Which", targetInput = "WorkflowId" } } } },
        });
        await WorkflowAsync(seed, "Wired", wired);

        (await CurrentWorkflowVersions.CallersOfAsync(db.WorkflowStore(), leaf, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_automation_source_lists_the_automations_bound_to_the_callers_and_not_those_bound_to_the_callee()
    {
        var seed = await SeedAsync(nameof(The_automation_source_lists_the_automations_bound_to_the_callers_and_not_those_bound_to_the_callee));
        await using var db = seed.Db;
        var leaf = await WorkflowAsync(seed, "Leaf", Sets(Channel3));
        var caller = await WorkflowAsync(seed, "Caller", HandsOn(leaf));
        var viaCaller = new Automation(Guid.NewGuid(), "Via caller", null, caller, JsonSerializer.Serialize(new { Lamp = seed.Lamp.Id }), true, false, seed.UserId, Now);
        var viaLeaf = new Automation(Guid.NewGuid(), "Via leaf", null, leaf, JsonSerializer.Serialize(new { Lamp = seed.Lamp.Id }), true, false, seed.UserId, Now);
        db.Automations.AddRange(viaCaller, viaLeaf);
        await db.SaveChangesAsync();

        var ids = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadCallersOfWorkflowAsync(leaf, CancellationToken.None);

        ids.Should().Equal(viaCaller.Id);
    }

    [Fact]
    public async Task An_automation_binding_passed_through_its_workflow_to_a_child_resolves_the_childs_key()
    {
        var seed = await SeedAsync(nameof(An_automation_binding_passed_through_its_workflow_to_a_child_resolves_the_childs_key));
        await using var db = seed.Db;
        var leaf = await WorkflowAsync(seed, "Leaf", Sets(Channel3));
        var caller = await WorkflowAsync(seed, "Caller", HandsOn(leaf));
        var automation = new Automation(Guid.NewGuid(), "Bound", null, caller, JsonSerializer.Serialize(new { Lamp = seed.Lamp.Id }), true, false, seed.UserId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var references = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForObjectsAsync([automation.Id], CancellationToken.None);

        references.Select(r => r.Reference).Should().BeEquivalentTo(["input:Lamp", $"input:Lamp:{Channel3}"]);
    }

    private static string SetsConfiguredDevice(Guid device) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput" },
            new { id = "set", blockTypeId = "SetDeviceState", configuration = new { DeviceId = device.ToString() } },
        },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set", mappings = new[] { new { sourceOutput = "Channel", targetInput = "CanonicalCapabilityKey" } } } },
    });

    private static string SetsWiredDeviceAndKey() => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "set", blockTypeId = "SetDeviceState" } },
        edges = new[]
        {
            new
            {
                id = "e", sourceNodeId = "in", targetNodeId = "set",
                mappings = new[] { new { sourceOutput = "Target", targetInput = "DeviceId" }, new { sourceOutput = "Channel", targetInput = "CanonicalCapabilityKey" } },
            },
        },
    });

    private static string HandsKeyOn(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in", blockTypeId = "WorkflowInput" },
            new { id = "go", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "go", mappings = new[] { new { sourceOutput = "Channel", targetInput = "Channel" } } } },
    });

    [Fact]
    public async Task A_literal_key_a_caller_hands_down_to_a_child_that_configures_the_device_is_read_for_the_device_and_for_the_caller()
    {
        var seed = await SeedAsync(nameof(A_literal_key_a_caller_hands_down_to_a_child_that_configures_the_device_is_read_for_the_device_and_for_the_caller));
        await using var db = seed.Db;
        var child = await WorkflowAsync(seed, "Child", SetsConfiguredDevice(seed.Lamp.Id));
        var middle = await WorkflowAsync(seed, "Middle", HandsKeyOn(child));
        var caller = await WorkflowAsync(seed, "Caller", Calls(middle, new { Channel = Channel3 }));
        var source = new WorkflowReferenceSource(db, db.WorkflowStore());

        var forDevice = await source.ReadForDeviceAsync(seed.Lamp.Id, CancellationToken.None);
        var forObject = await source.ReadForObjectsAsync([caller], CancellationToken.None);

        var reference = forDevice.Should().ContainSingle(item => item.ObjectId == caller).Subject;
        reference.Reference.Should().Be($"node:call:input:Channel:{Channel3}");
        reference.DeviceId.Should().Be(seed.Lamp.Id);
        forObject.Should().ContainSingle().Which.Reference.Should().Be(reference.Reference);
        forDevice.Should().Contain(item => item.ObjectId == child, "the child still reports its own configured device");
    }

    [Fact]
    public async Task A_bound_key_with_a_device_a_called_workflow_gets_as_a_literal_is_read_for_the_device_and_for_the_automation()
    {
        var seed = await SeedAsync(nameof(A_bound_key_with_a_device_a_called_workflow_gets_as_a_literal_is_read_for_the_device_and_for_the_automation));
        await using var db = seed.Db;
        var child = await WorkflowAsync(seed, "Child", SetsWiredDeviceAndKey());
        var wired = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in", blockTypeId = "WorkflowInput" },
                new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = child.ToString(), Target = seed.Lamp.Id.ToString() } },
            },
            edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "call", mappings = new[] { new { sourceOutput = "Key", targetInput = "Channel" } } } },
        });
        var workflow = await WorkflowAsync(seed, "Wired", wired, parameters: """[{"name":"Key","displayName":"Key","type":"String","isRequired":true}]""");
        var automation = new Automation(Guid.NewGuid(), "Bound", null, workflow, JsonSerializer.Serialize(new { Key = Channel3 }), true, false, seed.UserId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        var source = new AutomationInputReferenceSource(db, db.WorkflowStore());

        var forDevice = await source.ReadForDeviceAsync(seed.Lamp.Id, CancellationToken.None);
        var forObject = await source.ReadForObjectsAsync([automation.Id], CancellationToken.None);

        var reference = forDevice.Should().ContainSingle().Subject;
        reference.ObjectId.Should().Be(automation.Id);
        reference.Reference.Should().Be($"input:Key:{Channel3}");
        reference.DeviceId.Should().Be(seed.Lamp.Id);
        forObject.Select(item => item.Reference).Should().Equal(reference.Reference);
    }

    private const string PropertyParameters = """[{"name":"Light","displayName":"Light","type":"Property<Boolean>","isRequired":true}]""";

    private static string SetsTarget() => JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "in", blockTypeId = "WorkflowInput" }, new { id = "set", blockTypeId = "SetProperty" } },
        edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "set", mappings = new[] { new { sourceOutput = "Light", targetInput = "Target" } } } },
    });

    private static string PassesTarget(Guid callee, Guid device, string key) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
            new { id = "call", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = new object[]
        {
            new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = "call", mappings = new Dictionary<string, object>
            {
                ["Light"] = new { type = "literal", literalValue = new { deviceId = device.ToString("D"), key } },
            } },
        },
    });

    [Fact]
    public async Task A_property_literal_a_caller_passes_to_a_child_that_writes_it_is_the_callers_write_for_the_device_and_the_object()
    {
        var seed = await SeedAsync(nameof(A_property_literal_a_caller_passes_to_a_child_that_writes_it_is_the_callers_write_for_the_device_and_the_object));
        await using var db = seed.Db;
        var child = await WorkflowAsync(seed, "Child", SetsTarget(), parameters: PropertyParameters);
        var caller = await WorkflowAsync(seed, "Caller", PassesTarget(child, seed.Lamp.Id, Channel3), parameters: "[]");
        var source = new WorkflowReferenceSource(db, db.WorkflowStore());

        var forDevice = await source.ReadForDeviceAsync(seed.Lamp.Id, CancellationToken.None);
        var forObject = await source.ReadForObjectsAsync([caller], CancellationToken.None);

        var reference = forDevice.Should().ContainSingle().Subject;
        reference.ObjectId.Should().Be(caller);
        reference.Reference.Should().Be($"node:call:input:Light:{Channel3}");
        reference.CapabilityKey.Should().Be(Channel3);
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
        forObject.Select(item => item.Reference).Should().Equal(reference.Reference);
    }

    [Fact]
    public async Task An_automations_property_binding_passed_through_its_workflow_to_a_childs_set_property_is_the_automations_write()
    {
        var seed = await SeedAsync(nameof(An_automations_property_binding_passed_through_its_workflow_to_a_childs_set_property_is_the_automations_write));
        await using var db = seed.Db;
        var child = await WorkflowAsync(seed, "Child", SetsTarget(), parameters: PropertyParameters);
        var handsOn = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in", blockTypeId = "WorkflowInput" },
                new { id = "go", blockTypeId = "SubWorkflow", configuration = new { WorkflowId = child.ToString() } },
            },
            edges = new[] { new { id = "e", sourceNodeId = "in", targetNodeId = "go", mappings = new[] { new { sourceOutput = "Light", targetInput = "Light" } } } },
        });
        var workflow = await WorkflowAsync(seed, "Caller", handsOn, parameters: PropertyParameters);
        var automation = new Automation(Guid.NewGuid(), "Bound", null, workflow,
            JsonSerializer.Serialize(new { Light = new { deviceId = seed.Lamp.Id.ToString("D"), key = Channel3 } }), true, false, seed.UserId, Now);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        var references = await new AutomationInputReferenceSource(db, db.WorkflowStore()).ReadForObjectsAsync([automation.Id], CancellationToken.None);

        var reference = references.Should().ContainSingle().Subject;
        reference.Reference.Should().Be($"input:Light:{Channel3}");
        reference.DeviceId.Should().Be(seed.Lamp.Id);
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
    }
}
