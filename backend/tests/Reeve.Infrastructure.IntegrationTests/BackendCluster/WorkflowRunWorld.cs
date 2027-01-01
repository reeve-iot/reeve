using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Workflows;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.IntegrationTests.Workflows;
using Reeve.Infrastructure.IntegrationTests.Workflows.Debugging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Debugging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed record WorkflowRunWorldSettings
{
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan LeafStopGrace { get; init; } = TimeSpan.FromMilliseconds(500);

    public bool DrainsBeforeStop { get; init; }

    public Func<IHostedService>? HostedWitness { get; init; }

    public IWorkflowRunKernels? Kernels { get; init; }

    public bool StoredPrograms { get; init; }

    public bool RealWorkflowGrain { get; init; }

    public IReadOnlyList<(string Id, string BlockTypeId)>? Callee { get; init; }

    public IReadOnlyList<(string Id, string BlockTypeId)>? InnerCallee { get; init; }

    public bool Traced { get; init; }

    public bool Debugging { get; init; }

    public IReadOnlyList<IWorkflowBlockFactory> ExtraBlocks { get; init; } = [];

    public Action<IServiceCollection>? Services { get; init; }

    public IOutgoingGrainCallFilter? OutgoingCalls { get; init; }

    public Action<WorkflowRunGrainOptions>? RunGrain { get; init; }

    public IHelperResolver? CompileHelpers { get; init; }

    public string? HelperPredicate { get; init; }

    public string TemplateExpression { get; init; } = "expr:false";

    public int TemplateTimeoutSeconds { get; init; } = 3600;

    public FakeTimeProvider? GrainClock { get; init; }

    public Action<IServiceCollection, string>? HelperHosting { get; init; }
}

internal sealed class OffsetClock : TimeProvider
{
    private long wallTicks;
    private long monotonicTicks;

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref monotonicTicks, by.Ticks);
        StepWallClock(by);
    }

    public void StepWallClock(TimeSpan by) => Interlocked.Add(ref wallTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref wallTicks));

    public override long GetTimestamp() =>
        base.GetTimestamp() + (long)(TimeSpan.FromTicks(Interlocked.Read(ref monotonicTicks)).TotalSeconds * TimestampFrequency);
}

internal sealed class WaitArrivals : IIncomingGrainCallFilter
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> arrived = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> released = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> told = new();

    public Task RunToldAsync(Guid executionId) => Signal(told, executionId).Task.WaitAsync(WorkflowRunWorld.Generous);

    public Task OfAsync(Guid executionId) => Of(executionId).Task.WaitAsync(WorkflowRunWorld.Generous);

    public Task ReleaseHandledAsync(Guid executionId) => Released(executionId).Task.WaitAsync(WorkflowRunWorld.Generous);

    public async Task Invoke(IIncomingGrainCallContext context)
    {
        var invoked = context.Invoke();
        switch (context.InterfaceMethod.Name)
        {
            case nameof(IWorkflowRunGrain.Settled):
                Of(context.TargetId.GetGuidKey()).TrySetResult();
                break;
            case nameof(IWorkflowGrain.Placed) when context.InterfaceMethod.DeclaringType == typeof(IWorkflowGrain):
                Of((Guid)context.Request.GetArgument(0)!).TrySetResult();
                break;
        }

        await invoked;
        switch (context.InterfaceMethod.Name)
        {
            case nameof(IWorkflowGrain.Released):
                Released((Guid)context.Request.GetArgument(0)!).TrySetResult();
                break;
            case nameof(IWorkflowRunGrain.Run):
                Signal(told, context.TargetId.GetGuidKey()).TrySetResult();
                break;
        }
    }

    private TaskCompletionSource Of(Guid executionId) => Signal(arrived, executionId);

    private TaskCompletionSource Released(Guid executionId) => Signal(released, executionId);

    private static TaskCompletionSource Signal(ConcurrentDictionary<Guid, TaskCompletionSource> signals, Guid executionId) =>
        signals.GetOrAdd(executionId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

internal sealed class WorkflowRunWorld : IAsyncDisposable
{
    public const string SleepBlockTypeId = "WaitForDuration";

    public static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan SleepDuration = TimeSpan.FromHours(10);

    public static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    public static readonly Guid CalleeOwner = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private readonly WorkflowRunWorldSettings settings;
    private readonly Dictionary<Guid, Guid> pins = [];
    private readonly ConcurrentDictionary<string, SiloHostLifetime> lifetimes = new();
    private readonly ConcurrentDictionary<string, WorkflowBlockRegistry> registries = new();
    private readonly List<ServiceProvider> frontDoors = [];
    private readonly ConcurrentBag<ServiceProvider> providers = [];
    private MachineCompiledWorkflow compiled = null!;

    private WorkflowRunWorld(WorkflowRunWorldSettings settings) => this.settings = settings;

    public BackendTestCluster Cluster { get; private set; } = null!;

    public OffsetClock Clock { get; } = new();

    public LeafBoard Board { get; } = new();

    public PlaceRecorder Places { get; } = new();

    public SegmentScopes Segments { get; } = new();

    public RecordedLogs Logs { get; } = new();

    public KernelTrace Trace { get; } = new();

    public WaitPlan Waits { get; } = new();

    public ConcurrentDictionary<string, int> MissingBlocks { get; } = new();

    public Exception? ProgramFault { get; set; }

    public TaskCompletionSource ProgramFaultThrown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentBag<WorkflowRunStop> Stops { get; } = [];

    public WaitArrivals Arrivals { get; } = new();

    private ConcurrentDictionary<Guid, int> Loads { get; } = new();

    public Guid WorkflowId { get; } = Guid.NewGuid();

    public Guid CalleeId { get; } = Guid.NewGuid();

    public Guid InnerCalleeId { get; } = Guid.NewGuid();

    public Guid VersionOf(Guid workflowId) => pins[workflowId];

    public PermissionBook Permissions { get; } = new();

    public LiveViewBook Live { get; } = new();

    public WorkflowRunCanceller Canceller(ClusterSilo silo)
    {
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(silo.Grains);
        var provider = DatabaseProvider();
        providers.Add(provider);
        return new WorkflowRunCanceller(new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()), cluster);
    }

    public async Task SupersedeAsync(Guid workflowId)
    {
        var versionId = Guid.NewGuid();
        await using (var provider = DatabaseProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            database.WorkflowVersions.Add(new WorkflowVersion(
                versionId, workflowId, 2, "{}", null, null, Owner, Clock.GetUtcNow(), isPublished: true));
            await database.SaveChangesAsync();
        }

        await ExecuteAsync($"UPDATE automation.workflows SET current_version_id = '{versionId}' WHERE id = '{workflowId}'");
    }

    public async Task<bool> VersionExistsAsync(Guid versionId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions.AnyAsync(version => version.Id == versionId);
    }

    public AuditBook Audits { get; } = new();

    public DebugBook Debugger { get; } = new();

    public IWorkflowMetrics DebugMetrics { get; } = Substitute.For<IWorkflowMetrics>();

    public RunMeter Meter { get; } = new();

    public static async Task<WorkflowRunWorld> StartAsync(
        int silos, IReadOnlyList<(string Id, string BlockTypeId)> nodes, WorkflowRunWorldSettings? settings = null)
    {
        var world = new WorkflowRunWorld(settings ?? new WorkflowRunWorldSettings());
        world.Cluster = await BackendTestCluster.StartAsync(0, world.Setup());
        await world.SeedAsync(nodes);
        for (var index = 0; index < silos; index++)
        {
            await world.Cluster.AddSiloAsync();
        }

        return world;
    }

    public void AnnounceStop(string silo) => lifetimes[silo].StopApplication();

    public void AnnounceStopOfAll()
    {
        foreach (var silo in Cluster.Silos)
        {
            AnnounceStop(silo.Name);
        }
    }

    public void TakeBackStopOfAll()
    {
        foreach (var silo in Cluster.Silos)
        {
            lifetimes[silo.Name].TakeBackStop();
        }
    }

    public int LoadsOf(Guid id) => Loads.GetValueOrDefault(id);

    public Task LoadedAsync(Guid id, int times) => Spin.UntilAsync(
        () => Task.FromResult(LoadsOf(id) >= times), Generous, $"the run was not loaded {times} times");

    public async Task<IReadOnlyList<Guid>> RunOthersAsync(int count)
    {
        var others = new List<Guid>();
        for (var index = 0; index < count; index++)
        {
            var id = await AdmitAsync();
            await Grain(Cluster.Silos[0], id).Run();
            await LoadedAsync(id, 1);
            others.Add(id);
        }

        return others;
    }

    public Task CancelSignalledStop() => Task.WhenAny(Stops.Select(stop => Task.Delay(Timeout.InfiniteTimeSpan, stop.Token)))
        .WaitAsync(Generous);

    public ClusterSilo Silo(string name) => Cluster.Silos.Single(silo => silo.Name == name);

    public void RemoveLateBlock()
    {
        foreach (var registry in registries.Values)
        {
            registry.ReplaceOwnedBlocks(ProbeLeafBlock.LateOwner, []);
        }
    }

    public void RestoreLateBlock()
    {
        foreach (var (silo, registry) in registries)
        {
            registry.ReplaceOwnedBlocks(ProbeLeafBlock.LateOwner, [new ProbeLeafBlock(ProbeLeafBlock.LateTypeId, silo, Board)]);
        }
    }

    public async Task<Guid> AdmitAsync(bool reconcile = true, bool recordsLogEntries = true, WorkflowRetryPolicy? retry = null)
    {
        await using var provider = BuildMain("admission");
        var store = provider.GetRequiredService<IMachineRunStore>();
        var blocks = provider.GetRequiredService<IWorkflowBlocks>();
        var options = provider.GetWorkflowExecutorOptions();
        var runner = provider.GetRequiredService<MachineLeafRunner>();
        var checks = new MachineLinkStartChecks(blocks, options, Clock.GetUtcNow());
        var linked = settings.StoredPrograms
            ? await MachineLinker.LinkStartAsync(
                await StoredRootAsync(provider), MachineLinkGates.AllowAll, checks, CancellationToken.None)
            : await compiled.LinkStartAsync(MachineLinkGates.AllowAll, checks, CancellationToken.None);
        var id = Guid.NewGuid();
        var begin = new MachineRunStart(id, Owner, new Dictionary<string, object?>(), null, null, [], null, retry);
        var started = MachineCore.Start(linked, runner.PolicyFor(linked.Program), begin, Clock.GetUtcNow());
        var admission = MachineRunAdmissions.Of(
            started, new MachineRunColumns(Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, recordsLogEntries));
        if (reconcile)
        {
            await new MachineWorkflowKernel(WorkflowId, new MachineWorkflowKernelServices(store, Clock)).StartAsync(admission, CancellationToken.None);
        }
        else
        {
            await using var database = DatabaseProvider();
            await database.QueueAsync(admission);
        }

        return id;
    }

    public async Task<string?> FailureCodeAsync(Guid id)
    {
        await using var provider = DatabaseProvider();
        var store = new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>());
        var snapshot = (await store.FindAsync(id))!;
        return RunImageSerializer.Deserialize(snapshot.Image).Ending?.Failure?.Code;
    }

    public ServiceProvider HostProvider(string name)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new BackendSiloName(BackendTestCluster.Build, name));
        services.AddBackendCluster();
        Register(services, name);
        return services.BuildServiceProvider();
    }

    public IWorkflowStarts FrontDoor(ClusterSilo silo) => FrontDoorServices(silo).GetRequiredService<IWorkflowStarts>();

    public ServiceProvider FrontDoorServices(ClusterSilo silo)
    {
        var services = new ServiceCollection();
        Register(services, $"front-door-{frontDoors.Count}");
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(silo.Grains);
        services.AddSingleton(cluster);
        services.Configure<WorkflowOptions>(options =>
        {
            options.TraceMode = WorkflowTraceMode.Full;
        });
        services.AddSingleton<IWorkflowStartAdmission>(
            new ReeveWorkflowStartAdmission(Enablement, new NothingScripted(), new NothingRetiring()));
        var validator = Substitute.For<IWorkflowNodeValidator>();
        validator.ValidateAsync(Arg.Any<WorkflowNodeValidationRequest>(), Arg.Any<CancellationToken>()).Returns([]);
        services.AddSingleton(validator);
        services.AddWorkflowStarts();
        var provider = services.BuildServiceProvider();
        frontDoors.Add(provider);
        return provider;
    }

    public EnablementBook Enablement { get; } = new();

    public ServiceProvider WakingHost(ClusterSilo silo, IAuthorizationService? authorization = null)
    {
        var services = new ServiceCollection();
        Register(services, $"waking-{frontDoors.Count}");
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(silo.Grains);
        services.AddSingleton(cluster);
        if (authorization is not null)
        {
            services.AddSingleton(authorization);
        }

        services.AddWorkflowRunWaking();
        var provider = services.BuildServiceProvider();
        frontDoors.Add(provider);
        return provider;
    }

    public async Task<ClusterSilo> HostOfAsync(Guid id)
    {
        var grain = Grain(Cluster.Silos[0], id).GetGrainId();
        var statistics = await Cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics();
        var host = statistics.Single(active => active.GrainId == grain).SiloAddress;
        return Cluster.Silos.Single(silo => silo.Address.Equals(host));
    }

    public async Task<bool> IsActiveAsync(Guid id)
    {
        var grain = Grain(Cluster.Silos[0], id).GetGrainId();
        var statistics = await Cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics();
        return statistics.Any(active => active.GrainId == grain);
    }

    public async Task<string?> StepInputsAsync(Guid id, string nodeId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionSteps.AsNoTracking()
            .Where(step => step.ExecutionLogId == id && step.NodeId == nodeId).Select(step => step.InputsJson).SingleAsync();
    }

    public async Task<string?> StepOutputsAsync(Guid id, string nodeId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionSteps.AsNoTracking()
            .Where(step => step.ExecutionLogId == id && step.NodeId == nodeId).Select(step => step.OutputsJson).SingleAsync();
    }

    public async Task ConfigureWorkflowAsync(
        Guid workflowId,
        WorkflowMode mode = WorkflowMode.Parallel,
        int maxConcurrentRuns = 10,
        WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop,
        int? executionTimeoutSeconds = null)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows
            .Where(workflow => workflow.Id == workflowId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(workflow => workflow.Mode, mode)
                .SetProperty(workflow => workflow.MaxConcurrentRuns, maxConcurrentRuns)
                .SetProperty(workflow => workflow.OverflowBehavior, overflow)
                .SetProperty(workflow => workflow.ExecutionTimeoutSeconds, executionTimeoutSeconds));
    }

    public async Task<IReadOnlyList<Guid>> RunIdsAsync(Guid workflowId)
    {
        await using var connection = new NpgsqlConnection(Cluster.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT execution_id FROM automation.machine_runs WHERE workflow_id = '{workflowId}'", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public WorkflowExecutionRuns Executions()
    {
        var provider = DatabaseProvider();
        providers.Add(provider);
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        return new WorkflowExecutionRuns(new EfMachineRunStore(scopes), scopes);
    }

    public async Task<RunImage> ImageAsync(Guid id)
    {
        await using var provider = DatabaseProvider();
        var store = new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>());
        return RunImageSerializer.Deserialize((await store.FindAsync(id))!.Image);
    }

    public async Task<IReadOnlyList<WorkflowExecutionLog>> HistoryAsync(Guid workflowId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs.AsNoTracking()
            .Where(log => log.WorkflowId == workflowId).ToListAsync();
    }

    public async Task<IReadOnlyList<string?>> EntryMessagesAsync(Guid executionLogId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogEntries.AsNoTracking()
            .Where(entry => entry.ExecutionLogId == executionLogId).Select(entry => (string?)entry.Message).ToListAsync();
    }

    public async Task<IReadOnlyList<WorkflowExecutionLogEntry>> EntriesAsync(Guid executionLogId)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogEntries.AsNoTracking()
            .Where(entry => entry.ExecutionLogId == executionLogId).OrderBy(entry => entry.Timestamp).ToListAsync();
    }

    public Task RewriteVersionAsync(Guid workflowId, IReadOnlyList<(string Id, string BlockTypeId)> nodes) =>
        RewriteDefinitionAsync(workflowId, GraphOf(nodes));

    public async Task RewriteDefinitionAsync(Guid workflowId, WorkflowDefinition definition, string? outputParametersJson = null)
    {
        var json = JsonSerializer.Serialize(definition);
        var versionId = pins[workflowId];
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions
            .Where(version => version.Id == versionId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(version => version.DefinitionJson, json)
                .SetProperty(version => version.OutputParametersJson, outputParametersJson));
    }

    public Task MoveVersionToTheCalleeAsync(Guid workflowId) =>
        ExecuteAsync($"UPDATE automation.workflow_versions SET workflow_id = '{CalleeId}', version_number = 2 WHERE id = '{pins[workflowId]}'");

    public async Task DeleteVersionAsync(Guid workflowId)
    {
        var versionId = pins[workflowId];
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions
            .Where(version => version.Id == versionId)
            .ExecuteDeleteAsync();
    }

    public async Task<MachineRunRow> MoveOnAsAnotherWriterAsync(Guid id, string key)
    {
        await using var provider = BuildMain("writer");
        var kernels = provider.GetRequiredService<WorkflowRunKernels>();
        await using var other = kernels.Open(id, new NoSchedule(), settings.RetryInterval);
        await other.ActivateAsync(null, CancellationToken.None);
        other.Deliver(new MachineRunDelivery(key, (await RowAsync(id)).WaitSequence));
        MachineRunStep step;
        do
        {
            step = await other.StepAsync(CancellationToken.None);
        }
        while (step is MachineRunStep.Continue);

        return await RowAsync(id);
    }

    public IWorkflowRunGrain Grain(ClusterSilo silo, Guid id) => silo.Grains.GetGrain<IWorkflowRunGrain>(id);

    public async Task<MachineRunRow> RowAsync(Guid id)
    {
        await using var provider = DatabaseProvider();
        var store = new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>());
        return (await store.FindAsync(id))!.Row;
    }

    public async Task<WorkflowExecutionLog> LogAsync(Guid id)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(log => log.Id == id);
    }

    public async Task<IReadOnlyList<string>> StepNodesAsync(Guid id)
    {
        await using var provider = DatabaseProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionSteps.AsNoTracking()
            .Where(step => step.ExecutionLogId == id).OrderBy(step => step.SortOrder).Select(step => step.NodeId).ToListAsync();
    }

    public async Task<MachineRunRow> UntilAsync(Guid id, Func<MachineRunRow, bool> reached, string failure)
    {
        MachineRunRow row = null!;
        await Spin.UntilAsync(
            async () =>
            {
                row = await RowAsync(id);
                return reached(row);
            },
            Generous,
            failure);
        return row;
    }

    public Task UntilAnyAsync(MachineRunState state) => Spin.UntilAsync(
        async () =>
        {
            foreach (var id in await RunIdsAsync(WorkflowId))
            {
                if ((await RowAsync(id)).State == state)
                {
                    return true;
                }
            }

            return false;
        },
        Generous,
        $"no run is {state}");

    public Task<MachineRunRow> FinishedAsync(Guid id) => UntilAsync(id, row => row.State == MachineRunState.Finished, "the run did not finish");

    public Task<MachineRunRow> ParkedAsync(Guid id) => UntilAsync(id, row => row.State == MachineRunState.Parked, "the run did not park");

    public async Task NoRemindersAsync() => await Spin.UntilAsync(
        async () => await Cluster.StoredReminderCountAsync(WorkflowRunSchedule.BackstopReminder) == 0
            && await Cluster.StoredReminderCountAsync(WorkflowRunSchedule.WakeReminder) == 0,
        Generous,
        "a reminder was left");

    public Task PlaceToldAsync() => Spin.UntilAsync(
        () => Task.FromResult(Places.Released.Contains(WorkflowId)), Generous, "the workflow grain was not told the place is free");

    public Task ReminderStoredAsync(string name) => Spin.UntilAsync(
        async () => await Cluster.StoredReminderCountAsync(name) == 1, Generous, $"the reminder '{name}' was not stored");

    public async Task DeactivateAsync(ClusterSilo silo, Guid id)
    {
        var grain = Grain(silo, id);
        var management = silo.Grains.GetGrain<IManagementGrain>(0);
        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
        await Spin.UntilAsync(
            async () =>
            {
                if ((await management.GetDetailedGrainStatistics()).All(active => active.GrainId != grain.GetGrainId()))
                {
                    return true;
                }

                try
                {
                    await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();
                    return false;
                }
                catch (WorkflowBlocksNotRegisteredYetException)
                {
                    return true;
                }
            },
            Generous,
            "the run grain stayed active");
    }

    public async ValueTask DisposeAsync()
    {
        Board.ReleaseAll();
        foreach (var frontDoor in frontDoors)
        {
            await frontDoor.DisposeAsync();
        }

        foreach (var provider in providers)
        {
            await provider.DisposeAsync();
        }

        await Cluster.DisposeAsync();
    }

    private SiloSetup Setup() => new()
    {
        Loggers = Logs,
        Clock = settings.GrainClock,
        DrainsBeforeStop = settings.DrainsBeforeStop,
        ServicesOfSilo = RegisterWithoutHostedServices,
        Silo = silo =>
        {
            silo.AddWorkflowRunGrain();
            silo.Services.Configure<WorkflowRunGrainOptions>(options =>
            {
                options.RetryInterval = settings.RetryInterval;
                options.ReminderPeriod = settings.RetryInterval;
                options.LeafStopGrace = settings.LeafStopGrace;
                settings.RunGrain?.Invoke(options);
            });
            silo.Services.Configure<WorkflowGrainOptions>(options => options.BackstopPeriod = settings.RetryInterval);
            silo.Services.AddSingleton(Places);
            silo.AddIncomingGrainCallFilter(Arrivals);
            silo.AddIncomingGrainCallFilter(Debugger);
            if (settings.OutgoingCalls is { } outgoing)
            {
                silo.AddOutgoingGrainCallFilter(outgoing);
            }

            silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(provider =>
            {
                Stops.Add(provider.GetRequiredService<WorkflowRunStop>());
                return new NoLifecycle();
            });
            silo.Services.PostConfigure<GrainTypeOptions>(options => options.Classes.RemoveWhere(
                type => typeof(IWorkflowGrain).IsAssignableFrom(type)
                    && type != (settings.RealWorkflowGrain ? typeof(WorkflowGrain) : typeof(RecordingWorkflowGrain))
                    || typeof(IWorkflowRunGrain).IsAssignableFrom(type) && type != typeof(WorkflowRunGrain)));
        },
    };

    private void RegisterWithoutHostedServices(IServiceCollection services, string name)
    {
        var hosted = services.Where(service => service.ServiceType == typeof(IHostedService)).ToList();
        Register(services, name);
        services.RemoveAll<IHostedService>();
        services.Add(hosted);
        if (settings.HostedWitness is { } witness)
        {
            services.AddSingleton(witness());
        }
    }

    private ServiceProvider BuildMain(string name)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        Register(services, name);
        var replicas = Substitute.For<IBackendReplicas>();
        replicas.Self.Returns(new ReplicaInfo(name, BackendTestCluster.Build, string.Empty, DateTimeOffset.MinValue));
        services.TryAddSingleton(replicas);
        return services.BuildServiceProvider();
    }

    private void Register(IServiceCollection services, string name)
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.TryAddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton<ILogger<WorkflowRunCalls>>(new Logger<WorkflowRunCalls>(Logs));
        services.Configure<WorkflowRunGrainOptions>(options => options.RetryInterval = settings.RetryInterval);
        AddDatabase(services);
        services.AddSingleton<IMachineRunStore>(provider => new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()));

        var registry = new WorkflowBlockRegistry(Blocks(name), [], scriptingOn: true);
        registries[name] = registry;
        services.AddSingleton(registry);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddWorkflows(workflows =>
            {
                workflows.ConfigureDbContext(options => options.UseNpgsql(Cluster.ConnectionString));
                foreach (var expressionNamespace in ReeveExpressionNamespaces.All)
                {
                    workflows.Defaults.ExpressionNamespaces.Add(expressionNamespace);
                }

                workflows.Seams.Store.Use<StateWorkflowStore>(ServiceLifetime.Scoped);
                workflows.Seams.Blocks.Use(_ => new CountingBlocks(registry, MissingBlocks));
                workflows.Seams.Authorization.Use(_ => Permissions);
                workflows.Seams.AuditSink.Use(_ => Audits);
                workflows.Seams.BlockSandbox.Use(_ => new SegmentSandbox());
                workflows.Defaults.DurableSleepBlockTypeIds.Add(SleepBlockTypeId);
            })
            .AddPostgreSqlSchema()
            .AddWorkflowEngine();

        services.AddSingleton(Substitute.For<IWorkflowBlockPools>());
        services.AddSingleton(Segments);
        services.AddScoped<SegmentMarker>();
        services.AddSingleton<IHelperResolver>(NullHelperResolver.Instance);
        services.AddSingleton<IWorkflowExecutionNotifier>(Live);
        var plugins = Substitute.For<IEnabledPlugins>();
        plugins.AreReadyAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddScoped(_ => plugins);
        services.AddOptions<WorkflowOptions>();
        services.AddSingleton<IConfigView<WorkflowDefinitionState>>(new StoredWorkflowDefinitions(Cluster.ConnectionString));
        services.AddTransient<PublishedWorkflowVersions>();
        services.AddWorkflowGrains();
        services.AddSingleton(Meter.For(name));
        services.AddSingleton<ILiveDeviceStates>(new FakeLiveDeviceStates());
        services.AddSingleton<ILiveHelperValues>(provider => new FakeLiveHelperValues(provider.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton(TestMatchGate.EveryDeviceVisible);
        services.AddSingleton(IngestViewCaching.Standalone(Substitute.For<ISystemClock>()));
        services.AddWorkflowRunGrain();
        var lifetime = lifetimes.GetOrAdd(name, _ => new SiloHostLifetime());
        services.AddSingleton(provider =>
        {
            provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(lifetime.StopApplication);
            return ActivatorUtilities.CreateInstance<WorkflowRunEligibility>(provider, lifetime);
        });
        if (settings.Debugging)
        {
            services.AddSingleton<IWorkflowDebugNotifier>(Debugger);
            services.AddSingleton(DebugMetrics);
            services.AddWorkflowDebugging();
        }

        if (!settings.StoredPrograms)
        {
            services.AddSingleton(_ => compiled.Compilation!);
            services.AddSingleton<IMachineProgramSource>(new Programs(this));
        }

        if (settings.Kernels is { } kernels)
        {
            services.AddSingleton(kernels);
        }

        if (settings.Traced)
        {
            services.AddSingleton<IWorkflowRunKernels>(provider =>
                new TracedKernels(provider.GetRequiredService<WorkflowRunKernels>(), Trace));
        }

        settings.HelperHosting?.Invoke(services, Cluster.ConnectionString);
        settings.Services?.Invoke(services);
    }

    private IWorkflowBlockFactory[] Blocks(string silo) =>
    [
        new HostProbeBlock(silo, Board),
        new ProbeLeafBlock(ProbeLeafBlock.LateTypeId, silo, Board),
        new PrivilegedProbeBlock(silo, Board),
        new AuthorizingSubWorkflowBlockFactory(),
        NewWaitBlock(),
        .. CheckedWaitBlocks(silo),
        new WaitTemplateBlockFactory(),
        new WaitForDurationBlockFactory(),
        new PropertyWaitBlock(PropertyWaitBlock.NumberTypeId, PropertyTargets.NumberTerm, PropertyWaitBlock.Temperature, Board),
        new PropertyWaitBlock(PropertyWaitBlock.TokensTypeId, PropertyTargets.TokenSetTerm, PropertyWaitBlock.Rooms, Board),
        new PropertyWaitBlock(PropertyWaitBlock.BrightnessTypeId, PropertyTargets.NumberTerm, PropertyWaitBlock.Brightness, Board),
        .. settings.ExtraBlocks,
    ];

    private void AddDatabase(IServiceCollection services) =>
        services.AddDbContext<WorkflowDbContext>(options => options.UseNpgsql(Cluster.ConnectionString).UseWorkflowPostgreSqlSchema());

    private ServiceProvider DatabaseProvider()
    {
        var services = new ServiceCollection();
        AddDatabase(services);
        return services.BuildServiceProvider();
    }

    private WaitBlock NewWaitBlock() => new(new RecordingLedger(), Waits);

    private async Task SeedAsync(IReadOnlyList<(string Id, string BlockTypeId)> nodes)
    {
        await SeedWorkflowAsync(WorkflowId, Owner, "run grain", nodes);
        if (settings.Callee is { } callee)
        {
            await SeedWorkflowAsync(CalleeId, CalleeOwner, "callee", callee, InnerCalleeId);
        }

        if (settings.InnerCallee is { } inner)
        {
            await SeedWorkflowAsync(InnerCalleeId, CalleeOwner, "inner callee", inner);
        }

        if (settings.StoredPrograms)
        {
            return;
        }

        var blocks = new WorkflowBlockRegistry(Blocks("compiler"), [], scriptingOn: true);
        var compilation = new CompilationOptions
        {
            NamespaceRegistrations = ReeveExpressionNamespaces.All,
            HelperResolver = settings.CompileHelpers ?? NullHelperResolver.Instance,
        };
        compiled = await MachineCompiledWorkflow.CompileAsync(
            GraphOf(nodes), new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty, compilation,
            workflowId: WorkflowId, versionId: pins[WorkflowId]) with { OwnerId = Owner };
    }

    private async Task SeedWorkflowAsync(
        Guid workflowId, Guid owner, string name, IReadOnlyList<(string Id, string BlockTypeId)> nodes, Guid? calls = null)
    {
        var versionId = Guid.NewGuid();
        pins[workflowId] = versionId;
        var json = settings.StoredPrograms ? JsonSerializer.Serialize(GraphOf(nodes, calls)) : "{}";
        await using (var provider = DatabaseProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            database.Workflows.Add(new Workflow(workflowId, name, null, owner, Clock.GetUtcNow()));
            await database.SaveChangesAsync();
            database.WorkflowVersions.Add(new WorkflowVersion(
                versionId, workflowId, 1, json, null, null, owner, Clock.GetUtcNow(), isPublished: true));
            await database.SaveChangesAsync();
        }

        await ExecuteAsync($"UPDATE automation.workflows SET current_version_id = '{versionId}' WHERE id = '{workflowId}'");
        await ExecuteAsync($"UPDATE automation.workflows SET mode = {(int)WorkflowMode.Parallel}, max_concurrent_runs = 10, max_queued_runs = 10 WHERE id = '{workflowId}'");
        await ExecuteAsync($"INSERT INTO automation.machine_run_budgets (workflow_id) VALUES ('{workflowId}') ON CONFLICT DO NOTHING");
    }

    private WorkflowDefinition GraphOf(IReadOnlyList<(string Id, string BlockTypeId)> nodes, Guid? calls = null)
    {
        var all = nodes.Select(node => new WorkflowNodeDefinition { Id = node.Id, BlockTypeId = node.BlockTypeId, Config = ConfigOf(node.BlockTypeId, calls ?? CalleeId) }).ToList();
        var path = new[] { "start" }.Concat(nodes.Select(node => node.Id)).ToList();
        return new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId, Config = [] },
                .. all,
            ],
            Edges = [.. path.Zip(path.Skip(1), (source, target) => new WorkflowConnectionDefinition { Id = $"{source}-{target}", SourceNodeId = source, TargetNodeId = target, Mappings = JsonSerializer.SerializeToElement(new Dictionary<string, object>()) })],
        };
    }

    private async Task<MachineLinkRoot> StoredRootAsync(IServiceProvider provider) => WorkflowPrograms.RootOf(
        WorkflowId,
        (await StoredCalleeAsync(provider, WorkflowId, pins[WorkflowId], CancellationToken.None))!,
        pins,
        new StoredCallees(this, provider));

    private async Task<MachineCallee?> StoredCalleeAsync(
        IServiceProvider provider, Guid workflowId, Guid versionId, CancellationToken cancellationToken)
    {
        using var scope = provider.GetRequiredService<IWorkflowRunScopeFactory>().CreateScope();
        var workflow = (await scope.Store.LoadAsync(workflowId, cancellationToken))!;
        var version = (await scope.Store.LoadVersionAsync(versionId, cancellationToken))!;
        var compiledVersion = await provider.GetRequiredService<WorkflowPrograms>().CompileAsync(version, pins, cancellationToken);
        return WorkflowPrograms.CalleeOf(workflow, compiledVersion);
    }

    private Dictionary<string, JsonElement> ConfigOf(string blockTypeId, Guid calls) => blockTypeId switch
    {
        "SubWorkflow" => new() { ["WorkflowId"] = JsonSerializer.SerializeToElement(calls.ToString()) },
        CheckedWaitBlock.FlagAndNumber => Predicate("expr:${item} && ${value} == 7"),
        CheckedWaitBlock.TextAndNumber => Predicate("expr:${item} == \"on\" && ${value} == 7"),
        PropertyWaitBlock.NumberTypeId or PropertyWaitBlock.TokensTypeId or PropertyWaitBlock.BrightnessTypeId => Predicate("expr:true"),
        HelperWaitBlock.TypeId => Predicate(settings.HelperPredicate!),
        "WaitTemplate" => new()
        {
            [WaitTemplateBlockFactory.ExpressionInput] = JsonSerializer.SerializeToElement(settings.TemplateExpression),
            ["TimeoutSeconds"] = JsonSerializer.SerializeToElement(settings.TemplateTimeoutSeconds),
        },
        SleepBlockTypeId => new() { ["DurationMs"] = JsonSerializer.SerializeToElement((int)SleepDuration.TotalMilliseconds) },
        _ => [],
    };

    private static Dictionary<string, JsonElement> Predicate(string expression) =>
        new() { [CheckedWaitBlock.Predicate] = JsonSerializer.SerializeToElement(expression) };

    private CheckedWaitBlock[] CheckedWaitBlocks(string silo) =>
    [
        new(CheckedWaitBlock.FlagAndNumber, "Boolean", silo, Board),
        new(CheckedWaitBlock.TextAndNumber, "String", silo, Board),
        new(CheckedWaitBlock.Unchecked, null, silo, Board),
    ];

    public Task WatchRunWritesAsync() => ExecuteAsync("""
        CREATE TABLE automation.watched_run_writes (execution_id uuid NOT NULL);
        CREATE FUNCTION automation.watch_run_write() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN INSERT INTO automation.watched_run_writes VALUES (COALESCE(NEW.execution_id, OLD.execution_id)); RETURN NULL; END $$;
        CREATE TRIGGER watch_run_write AFTER INSERT OR UPDATE OR DELETE ON automation.machine_runs
            FOR EACH ROW EXECUTE FUNCTION automation.watch_run_write();
        """);

    public async Task<long> RunWritesAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(Cluster.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM automation.watched_run_writes WHERE execution_id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public Task DeleteRunAsync(Guid id) =>
        ExecuteAsync($"DELETE FROM automation.machine_runs WHERE execution_id = '{id}'");

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Cluster.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class StoredCallees(WorkflowRunWorld world, IServiceProvider provider) : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            await world.StoredCalleeAsync(provider, workflowId, versionId, cancellationToken);
    }

    private sealed class NoLifecycle : ILifecycleParticipant<ISiloLifecycle>
    {
        public void Participate(ISiloLifecycle lifecycle)
        {
        }
    }

    private sealed class NoSchedule : IMachineWakeScheduler
    {
        public ValueTask SetBackstopAsync(bool armed, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask SetWakeAsync(MachineWake? wake, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class NoCallees : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MachineCallee?>(null);
    }

    private sealed class Programs(WorkflowRunWorld world) : IMachineProgramSource
    {
        public Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken)
        {
            world.Loads.AddOrUpdate(image.ExecutionId, 1, (_, count) => count + 1);
            if (world.ProgramFault is { } fault)
            {
                world.ProgramFaultThrown.TrySetResult();
                return Task.FromException<MachineLinkRoot>(fault);
            }

            var source = world.compiled;
            return Task.FromResult(new MachineLinkRoot(
                source.Program, source.Verdict, source.WorkflowId, source.OwnerId, source.RunPolicy,
                new Dictionary<Guid, Guid> { [source.WorkflowId] = source.Verdict.WorkflowVersionId }, new NoCallees()));
        }
    }
}
