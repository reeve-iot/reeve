using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PooledBlockResumeTests : IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string Echoed = "echoed-by-the-pool";

    private static readonly TimeSpan Guard = PoolHostContainer.Guard;
    private static readonly Guid TriggerId = Guid.NewGuid();

    private readonly IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IServiceScope scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider serviceProvider = Substitute.For<IServiceProvider>();
    private readonly IWorkflowExecutionNotifier notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly SelectedPaths paths = new();
    private PoolHostContainer container = null!;
    private WorkflowBlockFacadeScope facadeScope = null!;
    private PooledPartsOwner owner = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions(Substitute.For<IPluginTypeDescriptorStore>(), [FixtureTypeId]));
        await container.StartAsync();
        await container.ReplicaAsync();
        owner = new PooledPartsOwner(
            FixtureTypeId, PoolFixtureAssemblies.PathOf("PluginForPool"), "1.0.0", PluginManifestPermissions.Empty);
        paths.Select(FixtureTypeId, new PluginAssemblyPathSelection.Resolved(owner.AssemblyPath, owner.Version, false));
        facadeScope = new WorkflowBlockFacadeScope(
            container.Services.GetRequiredService<PooledBlockRuntime>(), NullLogger<WorkflowBlockFacadeScope>.Instance);
        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
        serviceProvider.GetService(typeof(WorkflowBlockFacadeScope)).Returns(facadeScope);
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(PoolHostFakes.Create(disposable: true).Host));
        serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(systemUsers);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await facadeScope.DisposeAsync().AsTask().WaitAsync(Guard);
        }
        finally
        {
            await container.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_parked_run_due_at_start_is_resumed_after_the_blocks_are_registered()
    {
        var db = TestDbContextFactory.Create(nameof(A_parked_run_due_at_start_is_resumed_after_the_blocks_are_registered));
        WorkflowContextForTests.ServedBy(serviceProvider, db);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "PooledBlockResume", null, DefinitionJson(), null, DeclaredOutputs, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, TriggerId);
        var beforeTheRestart = Registrar(new WorkflowBlockRegistry([new WaitForTriggerBlockFactory()], []), out var firstRegistry);
        await beforeTheRestart.RegisterAtBootAsync(CancellationToken.None).WaitAsync(Guard);
        var suspended = await Engine(firstRegistry).ExecuteAsync(workflow.Id, null, null).WaitAsync(Guard);
        suspended.Should().BeEmpty("the run is parked at its wait");
        db.ClearBoth();
        var suspension = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking().SingleAsync(row => row.WorkflowId == workflow.Id);
        var resume = new ResumeContext
        {
            SuspensionId = suspension.Id,
            ExecutionLogId = suspension.ExecutionLogId,
            WorkflowId = suspension.WorkflowId,
            BlockId = suspension.BlockId,
            Kind = suspension.Kind,
            OutcomeJson = """{"outcome":"satisfied"}""",
            StatePayloadJson = suspension.StatePayloadJson,
            SuspendedAtUtc = suspension.SuspendedAtUtc,
        };
        var afterTheRestart = Registrar(new WorkflowBlockRegistry([new WaitForTriggerBlockFactory()], []), out var secondRegistry);
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(false, null), afterTheRestart);
        var resumer = Resumer(secondRegistry, gate);

        afterTheRestart.IsHolding.Should().BeTrue("the boot pass has not ended");
        var held = await resumer.ResumeFromSuspensionAsync(resume, CancellationToken.None).WaitAsync(Guard);
        db.ClearBoth();

        held.Should().Be(WorkflowResumeOutcome.Deferred, "a resume that meets the gate before the blocks are registered is deferred, never abandoned");
        (await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(row => row.Id == suspension.ExecutionLogId))
            .Status.Should().Be(WorkflowExecutionStatus.Running);

        await afterTheRestart.RegisterAtBootAsync(CancellationToken.None).WaitAsync(Guard);
        afterTheRestart.IsHolding.Should().BeFalse();
        var resumed = await resumer.ResumeFromSuspensionAsync(resume, CancellationToken.None).WaitAsync(Guard);
        db.ClearBoth();

        resumed.Should().Be(WorkflowResumeOutcome.Resumed);
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(row => row.Id == suspension.ExecutionLogId);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.OutputsJson!)!["echoed"].GetString().Should().Be(Echoed);
    }

    private static string DeclaredOutputs => """[{"name":"echoed","type":"String"}]""";

    private static string DefinitionJson() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput" },
            new
            {
                id = "waiter",
                blockTypeId = "WaitForTrigger",
                configuration = new Dictionary<string, object?> { ["TriggerIds"] = TriggerId.ToString(), ["TimeoutSeconds"] = 600 },
            },
            new { id = "echo", blockTypeId = "pool-fixture.echo", configuration = new { Mode = "Plain" } },
            new { id = "wo", blockTypeId = "WorkflowOutput" },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "start", targetNodeId = "waiter" },
            new
            {
                id = "c2",
                sourceNodeId = "waiter",
                targetNodeId = "echo",
                mappings = new Dictionary<string, object> { ["Text"] = new { type = "literal", literalValue = Echoed } },
            },
            new { id = "c3", sourceNodeId = "echo", targetNodeId = "wo", mappings = new[] { new { sourceOutput = "Echoed", targetInput = "echoed" } } },
        },
    });

    private PooledPartsRegistrar Registrar(WorkflowBlockRegistry registry, out WorkflowBlockRegistry same)
    {
        same = registry;
        return new PooledPartsRegistrar(
            container.Types, paths, TestTypeRegistry.Create(), registry, new TriggerPluginRegistry([], []), new AutomationTriggerReloader(), new NativeBootLedger(), TestPluginRuntimeRecords.Create(),
            container.Replicas, new SafeModeState(false, null), TimeProvider.System, new PluginTypeActivationGate(),
            container.Services.GetRequiredService<PooledTriggerServices>(), new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots(), NullLogger<PooledPartsRegistrar>.Instance, [owner]);
    }

    private WorkflowEngine Engine(WorkflowBlockRegistry registry) => TestWorkflowEngine.Create(
        scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier,
        Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()), suspensionService: Suspensions());

    private WorkflowRunResumer Resumer(WorkflowBlockRegistry registry, IWorkflowExecutionGate gate) => TestWorkflowEngine.Resumer(
        scopeFactory, registry, NullLoggerFactory.Instance, new ReeveWorkflowMetrics(TestDomainMetrics.Create()), notifier,
        Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()),
        executionGate: gate, suspensionService: Suspensions());

    private WorkflowSuspensionService Suspensions() => new(
        scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance);

    private sealed class SelectedPaths : IPluginAssemblyPaths
    {
        private readonly Dictionary<string, PluginAssemblyPathSelection> selections = new(StringComparer.OrdinalIgnoreCase);

        public void Select(string pluginTypeId, PluginAssemblyPathSelection selection) => selections[pluginTypeId] = selection;

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            selections.TryGetValue(pluginTypeId, out var selection) ? selection : new PluginAssemblyPathSelection.Missing(false);

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }
}
