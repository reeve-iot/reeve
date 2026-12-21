#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.IntegrationTests.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitKeyRoutingTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const string Brightness = "light.brightness";

    private sealed record Routing(
        SeededOwner Owner, OneXWakeRig Rig, IReadOnlyList<string> MachineKeys, List<WorkflowSuspensionWake> Wakes, Func<Task<Guid>> ParkedRun);

    private static IReadOnlyList<string> KeysOf(MachineDriveResult run)
    {
        var spec = run.Events.OfType<NodeWaiting>().Single().Spec;
        return spec switch
        {
            RunImageWaitTrigger trigger => trigger.Keys,
            RunImageWaitRecheck recheck => recheck.Keys,
            _ => throw new InvalidOperationException($"A {spec.GetType().Name} has no keys."),
        };
    }

    private static async Task<IReadOnlyList<string>> MachineKeysAsync(SeededOwner owner, GraphStep wait)
    {
        var graph = MachineGraphs.Chain(wait, new GraphStep("after", "recording"));
        var world = ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects());
        return KeysOf(await new MachineReferenceDriver(world).RunAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    private static async Task<Routing> OneXAsync(
        SeededOwner owner, string definition, ReeveWorkflow.Abstractions.IWorkflowBlockFactory block, WorkflowSuspensionKind kind, IReadOnlyList<string> machineKeys)
    {
        var db = TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false);
        var scopes = OneXWakeRig.ScopesOver(owner.DatabaseName, db, withAuthorization: true);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "Key routing", null, definition, null, """[{"name":"outcome","type":"String"}]""", true, owner.UserId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        var rig = OneXWakeRig.Wire(scopes, block, kind, "replica-key-routing");
        await rig.Engine.ExecuteAsync(workflow.Id, fire: null, inputParameters: null);
        var wakes = new List<WorkflowSuspensionWake>();
        rig.Source.Subscribe((wake, _) =>
        {
            lock (wakes) wakes.Add(wake);
            return Task.CompletedTask;
        });
        return new Routing(owner, rig, machineKeys, wakes, async () =>
        {
            db.ClearBoth();
            return (await db.WorkflowStore().WorkflowSuspensions.AsNoTracking().Where(row => row.WorkflowId == workflow.Id).SingleAsync()).ExecutionLogId;
        });
    }

    private static string TriggerDefinition(string triggerIds) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "wf-in", blockTypeId = "WorkflowInput" },
            new
            {
                id = "w",
                blockTypeId = "WaitForTrigger",
                configuration = new Dictionary<string, object?> { ["TriggerIds"] = triggerIds, ["TimeoutSeconds"] = 600 },
            },
        },
        edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "w" } },
    });

    private static string PropertyDefinition(Guid deviceId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "wf-in", blockTypeId = "WorkflowInput" },
            new
            {
                id = "w",
                blockTypeId = "WaitForProperty",
                configuration = new Dictionary<string, object?> { ["Predicate"] = "expr:${value} > 20", ["TimeoutSeconds"] = 600 },
                typeArguments = new Dictionary<string, string> { ["T"] = "Number" },
            },
            new { id = "wf-out", blockTypeId = "WorkflowOutput" },
        },
        edges = new object[]
        {
            new
            {
                id = "c1", sourceNodeId = "wf-in", targetNodeId = "w",
                mappings = new Dictionary<string, object?>
                {
                    ["Target"] = new { type = "literal", literalValue = new { deviceId = deviceId.ToString("D"), key = Brightness } },
                },
            },
            new
            {
                id = "c2", sourceNodeId = "w", targetNodeId = "wf-out",
                mappings = new[] { new { sourceOutput = "Outcome", targetInput = "outcome" } },
            },
        },
    });

    private static async Task<(Routing Routing, Guid[] Triggers)> TriggerRoutingAsync(string name)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(name);
        var triggers = new[]
        {
            await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId),
            await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId),
            await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId),
        };
        var ids = $"{triggers[0]:N},{triggers[1]:N}".ToUpperInvariant();
        var wait = new GraphStep("w", "WaitForTrigger")
        {
            Config = new Dictionary<string, object?> { ["TriggerIds"] = ids, ["TimeoutSeconds"] = 60 },
        };
        var keys = await MachineKeysAsync(owner, wait);
        var routing = await OneXAsync(owner, TriggerDefinition(ids), new WaitForTriggerBlockFactory(TimeProvider.System), WorkflowSuspensionKind.WaitForTrigger, keys);
        return (routing, triggers);
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_trigger_fire_wakes_the_1x_row_exactly_when_the_machine_wait_lists_the_trigger_in_the_D_form(int index, bool routed)
    {
        var (routing, triggers) = await TriggerRoutingAsync($"{nameof(A_trigger_fire_wakes_the_1x_row_exactly_when_the_machine_wait_lists_the_trigger_in_the_D_form)}{index}");
        var key = triggers[index].ToString("D");

        var woken = await routing.Rig.Source.WakeAndNameRunsWaitingForAsync(
            key, () => new Dictionary<string, object?> { ["door"] = "open" }, _ => Task.FromResult(true), TestContext.Current.CancellationToken);

        routing.MachineKeys.Contains(key).Should().Be(routed);
        (woken.Count == 1).Should().Be(routed);
        routing.Wakes.Count.Should().Be(woken.Count);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_match_gate_that_refuses_publishes_no_wake_though_the_machine_wait_lists_the_trigger()
    {
        var (routing, triggers) = await TriggerRoutingAsync(nameof(A_match_gate_that_refuses_publishes_no_wake_though_the_machine_wait_lists_the_trigger));
        var key = triggers[1].ToString("D");

        var woken = await routing.Rig.Source.WakeAndNameRunsWaitingForAsync(
            key, () => new Dictionary<string, object?> { ["door"] = "open" }, _ => Task.FromResult(false), TestContext.Current.CancellationToken);

        routing.MachineKeys.Should().Contain(key);
        woken.Should().BeEmpty();
        routing.Wakes.Should().BeEmpty();
    }

    private static async Task<(Routing Routing, Guid Device, Guid OtherDevice)> PropertyRoutingAsync(string name)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(name);
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var other = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var wait = new GraphStep("w", "WaitForProperty")
        {
            Config = new Dictionary<string, object?> { ["Predicate"] = "expr:${value} > 20", ["TimeoutSeconds"] = 60 },
            Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = device.ToString("D"), key = Brightness } },
            TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
        };
        var keys = await MachineKeysAsync(owner, wait);
        var routing = await OneXAsync(owner, PropertyDefinition(device), new WaitForPropertyBlockFactory(TimeProvider.System), WorkflowSuspensionKind.Predicate, keys);
        return (routing, device, other);
    }

    private static Task<int> ChangeAsync(Routing routing, Guid device, string property, CanonicalCapabilityStateValue value, IWorkflowOwnerDeviceView view) =>
        routing.Rig.Source.WakeRunsWaitingOnPropertiesAsync(
            device, new Dictionary<string, CanonicalCapabilityStateValue?> { [property] = value }, view, TestContext.Current.CancellationToken);

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(false, Brightness)]
    [InlineData(true, Brightness)]
    [InlineData(false, "light.isOn")]
    public async Task A_property_change_wakes_the_1x_row_exactly_when_the_machine_wait_lists_the_device_and_property_key(bool onTheOtherDevice, string property)
    {
        var (routing, device, other) = await PropertyRoutingAsync(
            $"{nameof(A_property_change_wakes_the_1x_row_exactly_when_the_machine_wait_lists_the_device_and_property_key)}{onTheOtherDevice}{property.Replace('.', '_')}");
        var changed = onTheOtherDevice ? other : device;
        var value = property == Brightness
            ? new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 30)
            : new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true);

        var woken = await ChangeAsync(routing, changed, property, value, TestTriggerSync.EveryDeviceVisible);

        var key = $"{changed:D}/{property}";
        routing.MachineKeys.Contains(key).Should().Be(!onTheOtherDevice && property == Brightness);
        (woken == 1).Should().Be(routing.MachineKeys.Contains(key));
        routing.Wakes.Count.Should().Be(woken);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_property_change_does_not_wake_a_run_the_owner_device_view_does_not_list_though_the_machine_wait_lists_the_key()
    {
        var (routing, device, _) = await PropertyRoutingAsync(
            nameof(A_property_change_does_not_wake_a_run_the_owner_device_view_does_not_list_though_the_machine_wait_lists_the_key));
        var view = new HidingOwnerDeviceView();
        view.LoseView(await routing.ParkedRun());

        var woken = await ChangeAsync(routing, device, Brightness, new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 30), view);

        routing.MachineKeys.Should().Contain($"{device:D}/{Brightness}");
        woken.Should().Be(0);
        routing.Wakes.Should().BeEmpty();
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_bare_device_key_is_only_a_scan_index_and_never_a_delivery_key()
    {
        var (routing, device, _) = await PropertyRoutingAsync(nameof(The_bare_device_key_is_only_a_scan_index_and_never_a_delivery_key));

        var woken = await ChangeAsync(
            routing, device, "light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true), TestTriggerSync.EveryDeviceVisible);

        routing.MachineKeys.Should().Contain(device.ToString("D"));
        routing.MachineKeys.Should().Contain($"{device:D}/{Brightness}");
        woken.Should().Be(0);
        routing.Wakes.Should().BeEmpty();
    }
}
