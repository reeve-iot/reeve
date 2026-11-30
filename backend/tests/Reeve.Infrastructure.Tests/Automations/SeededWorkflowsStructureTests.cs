using System.Text.Json;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class SeededWorkflowsStructureTests
{
    private static ReeveDbContext NewInMemoryContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static DemoContentTarget TestTarget()
    {
        var userId = Guid.NewGuid();
        return new DemoContentTarget(
            HomeId: Guid.NewGuid(),
            OwnerUserId: userId,
            WorkflowOwnerUserId: userId,
            ManageFavorites: false);
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task Every_seeded_workflow_has_single_start_reachable_and_no_join_collision()
    {
        await using var ctx = NewInMemoryContext();
        var builder = new DemoContentBuilder(ctx, ctx.WorkflowStore(), WorkflowContextForTests.TransactionFor(ctx), new FixedClock(), draftPublisher: null!, new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(DemoBlocks(), null), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), NSubstitute.Substitute.For<Reeve.Application.Automations.IAutomationService>(), NullLogger<DemoContentBuilder>.Instance, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
        await builder.SeedWorkflowLibraryForStructureTestAsync(TestTarget(), CancellationToken.None);

        var defs = await ctx.WorkflowStore().WorkflowVersions
            .Join(ctx.WorkflowStore().Workflows, v => v.WorkflowId, w => w.Id, (v, w) => new { w.Name, Json = v.DefinitionJson, Inputs = v.InputParametersJson, Outputs = v.OutputParametersJson })
            .ToListAsync();

        defs.Should().HaveCountGreaterThanOrEqualTo(15,
            "the demo seed must produce at least 15 workflow versions (sanity: catches a broken seam that enumerates zero)");

        var failures = new List<string>();
        foreach (var d in defs)
        {
            try
            {
                var def = JsonSerializer.Deserialize<WorkflowDefinition>(d.Json, WorkflowGraphHelpers.JsonOptions);
                WorkflowGraphHelpers.ValidateAllCanvases(def!);
            }
            catch (WorkflowValidationException ex)
            {
                failures.Add($"'{d.Name}': {ex.Message}");
            }

            try
            {
                ReeveWorkflow.Editor.WorkflowDefinitionAdmission.Ensure(d.Json, d.Inputs, d.Outputs);
            }
            catch (ReeveWorkflow.Core.Execution.InvalidWorkflowDefinitionException ex)
            {
                failures.Add($"'{d.Name}' is unreadable: {ex.Message}");
            }
        }

        failures.Should().BeEmpty(
            $"all seeded workflows (root canvas AND every sub-canvas) must have a single WorkflowInput root " +
            $"and pass graph validation. Failing workflows ({failures.Count}):\n{string.Join("\n", failures)}");
    }

    private static WorkflowBlockRegistry DemoBlocks() => new(
        [
            new IfElseBlockFactory(), new SendNotificationBlockFactory(), new ActivateSceneBlockFactory(),
            new CSharpScriptBlockFactory(), new WaitForDurationBlockFactory(), new SetPropertyBlockFactory(),
            new GetPropertyBlockFactory(), new AuthorizingSubWorkflowBlockFactory(), new IncrementHelperBlockFactory(),
        ],
        []);

    [Fact]
    public async Task Every_seeded_workflow_compiles_as_publish_would_compile_it_callees_first()
    {
        await using var ctx = NewInMemoryContext();
        var builder = new DemoContentBuilder(ctx, ctx.WorkflowStore(), WorkflowContextForTests.TransactionFor(ctx), new FixedClock(), draftPublisher: null!, new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(DemoBlocks(), null), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), NSubstitute.Substitute.For<Reeve.Application.Automations.IAutomationService>(), NullLogger<DemoContentBuilder>.Instance, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
        await builder.SeedWorkflowLibraryForStructureTestAsync(TestTarget(), CancellationToken.None);
        var store = ctx.WorkflowStore();
        var workflows = await store.Workflows.Include(w => w.DraftVersion).ToDictionaryAsync(w => w.Id);
        var order = WorkflowDraftPublisher.CalleesFirst([.. workflows.Keys], workflows.ToDictionary(w => w.Key, w => (string?)w.Value.DraftVersion!.DefinitionJson));
        var compiler = TestWorkflowEngine.CompilerOver(store, DemoBlocks());

        var failures = new List<string>();
        foreach (var id in order)
        {
            var workflow = workflows[id];
            var draft = workflow.DraftVersion!;
            var check = await compiler.CheckAsync(draft.DefinitionJson, draft.InputParametersJson, draft.OutputParametersJson, CancellationToken.None);
            failures.AddRange(check.Diagnostics.Select(x => $"'{workflow.Name}': {x.RuleId}: {x.Message}"));
            failures.AddRange(check.UnresolvedWorkflowIds.Select(x => $"'{workflow.Name}': its callee {x} has no current version"));
            workflow.SetCurrentVersion(draft, DateTimeOffset.UnixEpoch);
            await store.SaveChangesAsync();
        }

        failures.Should().BeEmpty("a demo workflow that does not compile is seeded as a draft, which nothing can run:\n{0}", string.Join("\n", failures));
    }

    private static readonly (string SourceId, string Type)[] SimulatorDevices =
    [
        ("living-room-ceiling-light", "light"), ("living-room-floor-lamp", "light"), ("living-room-tv-plug", "outlet"),
        ("living-room-blinds", "cover"), ("living-room-motion-sensor", "sensor"), ("living-room-ac", "climate"),
        ("living-room-tv", "mediaplayer"), ("living-room-vacuum", "vacuum"), ("kitchen-ceiling-spots", "switch"),
        ("kitchen-coffee-outlet", "outlet"), ("kitchen-leak-sensor", "sensor"), ("kitchen-smoke-co-alarm", "smokecodetector"),
        ("kitchen-gas-detector", "gasdetector"), ("bedroom-bedside-lamp", "light"), ("bedroom-climate-sensor", "sensor"),
        ("bedroom-trv", "climate"), ("bedroom-curtains", "cover"), ("bedroom-humidifier", "humidifier"),
        ("bathroom-dehumidifier", "humidifier"), ("bathroom-towel-rail", "switch"), ("bathroom-water-heater", "waterheater"),
        ("bathroom-leak-sensor", "sensor"), ("hallway-smoke-detector", "smokedetector"), ("front-door-lock", "lock"),
        ("front-door-contact", "sensor"), ("hallway-scene-controller", "scenecontroller"), ("hallway-alarm-panel", "alarmcontrolpanel"),
        ("garage-door", "cover"), ("garden-outdoor-light", "light"), ("garden-weather-station", "sensor"),
        ("garden-soil-probe", "sensor"), ("garden-irrigation-valve", "valve"), ("garden-siren", "siren"),
        ("utility-energy-meter", "sensor"), ("utility-water-main-valve", "valve"),
    ];

    private sealed class SimulatorDeviceTypes(IReadOnlyDictionary<Guid, DeviceType> types) : IPropertyTargetDeviceTypes
    {
        public Task<IReadOnlyDictionary<Guid, DeviceType>> ReadLiveAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DeviceType>>(
                deviceIds.Where(types.ContainsKey).ToDictionary(id => id, id => types[id]));
    }

    [Fact]
    public async Task Every_seeded_property_binding_passes_the_automation_save_check_against_the_simulator_devices()
    {
        var inventory = SimulatorDevices.ToDictionary(d => d.SourceId, _ => Guid.NewGuid(), StringComparer.Ordinal);
        var types = SimulatorDevices.ToDictionary(
            d => inventory[d.SourceId], d => Enum.TryParse<DeviceType>(d.Type, ignoreCase: true, out var t) ? t : DeviceType.Unknown);
        await using var ctx = NewInMemoryContext();
        var builder = new DemoContentBuilder(ctx, ctx.WorkflowStore(), WorkflowContextForTests.TransactionFor(ctx), new FixedClock(), draftPublisher: null!, new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(DemoBlocks(), null), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), NSubstitute.Substitute.For<Reeve.Application.Automations.IAutomationService>(), NullLogger<DemoContentBuilder>.Instance, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
        await builder.SeedWorkflowLibraryForStructureTestAsync(TestTarget(), CancellationToken.None, inventory);
        var drafts = await ctx.WorkflowStore().Workflows.Include(w => w.DraftVersion).ToDictionaryAsync(w => w.Id, w => w.DraftVersion!.InputParametersJson);
        var automations = await ctx.Automations.ToListAsync();

        var refusals = new List<string>();
        var propertyBindings = 0;
        foreach (var automation in automations)
        {
            var declared = JsonDocument.Parse(drafts[automation.WorkflowId]).RootElement.EnumerateArray()
                .Where(p => PropertyTargets.TryReadArgument(p.GetProperty("type").GetString()!, out _))
                .Select(p => p.GetProperty("name").GetString()!)
                .ToList();
            var bound = JsonDocument.Parse(automation.InputParametersJson!).RootElement;
            foreach (var name in declared)
            {
                if (bound.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
                    propertyBindings++;
                else
                    refusals.Add($"'{automation.Name}': its Property parameter '{name}' is unbound");
            }

            var judged = await PropertyBindingCheck.JudgeAsync(drafts[automation.WorkflowId], automation.InputParametersJson,
                new SimulatorDeviceTypes(types), CancellationToken.None);
            refusals.AddRange(judged.Select(r => $"'{automation.Name}' {r.Parameter}: {r.Refusal.Code}: {r.Refusal.Message}"));
        }

        propertyBindings.Should().BeGreaterThan(0, "the demo automations drive devices through Property parameters");
        refusals.Should().BeEmpty("the automation save refuses such a binding, so its automation could never be saved again:\n{0}",
            string.Join("\n", refusals));
    }
}
