using Reeve.PluginPackaging.Loading;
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
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

public abstract class PooledBlockResumeTests(PoolTransport transport) : IAsyncLifetime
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
    private protected PoolHostContainer container = null!;
    private WorkflowBlockFacadeScope facadeScope = null!;
    private PooledPartsOwner owner = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport });
        await container.StartAsync();
        await container.ReplicaAsync();
        owner = new PooledPartsOwner(
            FixtureTypeId, PoolFixtureAssemblies.PathOf("PluginForPool"), "1.0.0", PluginManifestPermissions.Empty,
            PluginDeclarations.Of(new PluginTypeDescriber().Describe(PoolFixtureAssemblies.PathOf("PluginForPool"), FixtureTypeId)));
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
    public async Task A_parked_run_is_resumed_once_the_blocks_are_registered()
    {
        var outputs = await ResumeParkedRunAsync(EchoDefinitionJson(), EchoedOutputs, nameof(A_parked_run_is_resumed_once_the_blocks_are_registered));

        outputs["echoed"].GetString().Should().Be(Echoed);
    }

    private protected async Task<Dictionary<string, JsonElement>> ResumeParkedRunAsync(string definitionJson, string declaredOutputs, string testName)
    {
        var db = TestDbContextFactory.Create($"{testName}_{transport}");
        WorkflowContextForTests.ServedBy(serviceProvider, db);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "PooledBlockResume", null, definitionJson, null, declaredOutputs, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SeedWaitableTriggerAsync(workflow.Id, userId, TriggerId);
        var beforeTheRestart = Registrar(new WorkflowBlockRegistry([new WaitForTriggerBlockFactory()], []), out var firstRegistry);
        await beforeTheRestart.RegisterBootAsync(CancellationToken.None).WaitAsync(Guard);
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
        var gate = new ReeveWorkflowExecutionGate(new SafeModeState(false, null));
        var resumer = Resumer(secondRegistry, gate);

        await afterTheRestart.RegisterBootAsync(CancellationToken.None).WaitAsync(Guard);
        var resumed = await resumer.ResumeFromSuspensionAsync(resume, CancellationToken.None).WaitAsync(Guard);
        db.ClearBoth();

        resumed.Should().Be(WorkflowResumeOutcome.Resumed);
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(row => row.Id == suspension.ExecutionLogId);
        log.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(log.OutputsJson!)!;
    }

    private protected static string EchoedOutputs => """[{"name":"echoed","type":"String"}]""";

    private protected static string ProcessOutputs => """[{"name":"process","type":"Int"}]""";

    private protected static string CountingDefinitionJson() => JsonSerializer.Serialize(new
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
            new { id = "count", blockTypeId = "pool-fixture.counting" },
            new { id = "wo", blockTypeId = "WorkflowOutput" },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "start", targetNodeId = "waiter" },
            new { id = "c2", sourceNodeId = "waiter", targetNodeId = "count" },
            new { id = "c3", sourceNodeId = "count", targetNodeId = "wo", mappings = new[] { new { sourceOutput = "Process", targetInput = "process" } } },
        },
    });

    private static string EchoDefinitionJson() => JsonSerializer.Serialize(new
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
            paths, TestTypeRegistry.Create(), registry, new TriggerPluginRegistry([], []), new AutomationTriggerReloader(), new NativeBootLedger(), TestPluginRuntimeRecords.Create(),
            new SafeModeState(false, null),
            container.Services.GetRequiredService<PooledTriggerServices>(), new Reeve.Tests.Shared.FixedPoolAssignments(), new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots(), new PluginTypeActivationGate(), NullLogger<PooledPartsRegistrar>.Instance, [owner]);
    }

    private WorkflowEngine Engine(WorkflowBlockRegistry registry) => TestWorkflowEngine.Create(
        scopeFactory, registry, NullLoggerFactory.Instance, TestDomainMetrics.Create(), notifier,
        Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()), suspensionService: Suspensions());

    private WorkflowRunResumer Resumer(WorkflowBlockRegistry registry, IWorkflowExecutionGate gate) => TestWorkflowEngine.Resumer(
        scopeFactory, registry, NullLoggerFactory.Instance, new ReeveWorkflowMetrics(TestDomainMetrics.Create()), notifier,
        Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()),
        executionGate: gate, suspensionService: Suspensions());

    private WorkflowSuspensionService Suspensions() => new(
        scopeFactory, TestDomainMetrics.Create());

    private sealed class SelectedPaths : IPluginAssemblyPaths
    {
        private readonly Dictionary<string, PluginAssemblyPathSelection> selections = new(StringComparer.OrdinalIgnoreCase);

        public void Select(string pluginTypeId, PluginAssemblyPathSelection selection) => selections[pluginTypeId] = selection;

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
            selections.TryGetValue(pluginTypeId, out var selection) ? selection : new PluginAssemblyPathSelection.Missing(false);

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }
}

[Collection("InfrastructureIntegration")]
public sealed class PooledBlockResumeTestsOverPipes() : PooledBlockResumeTests(PoolTransport.Pipes);

[Collection("InfrastructureIntegration")]
public sealed class PooledBlockResumeTestsOverWebSocket() : PooledBlockResumeTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_resumed_run_executes_its_block_in_the_connecting_process()
    {
        var outputs = await ResumeParkedRunAsync(CountingDefinitionJson(), ProcessOutputs, nameof(A_resumed_run_executes_its_block_in_the_connecting_process));

        outputs["process"].GetInt64().Should().Be((long)container.ConnectedProcess!.ProcessId);
    }
}
