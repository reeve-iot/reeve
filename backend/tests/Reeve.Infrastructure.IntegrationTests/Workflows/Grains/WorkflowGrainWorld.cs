using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Grains;

internal sealed class RecordingAuditSink : IWorkflowAuditSink
{
    private readonly ConcurrentQueue<WorkflowAuditEvent> events = new();

    public bool Fails { get; set; }

    public IReadOnlyList<WorkflowAuditEvent> Events => [.. events];

    public Task WriteAsync(WorkflowAuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        events.Enqueue(auditEvent);
        return Fails ? Task.FromException(new InvalidOperationException("The audit sink failed.")) : Task.CompletedTask;
    }
}

internal sealed class WorkflowGrainWorld : IAsyncDisposable
{
    public const string Backstop = "backstop";

    private static readonly Guid Owner = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private readonly ReeveDbContext database;
    private readonly ServiceProvider services;
    private readonly string connectionString;
    private readonly TimeSpan backstopPeriod;

    private IMachineRunStore? siloStore;

    private WorkflowGrainWorld(ReeveDbContext database, TimeSpan backstopPeriod)
    {
        this.database = database;
        this.backstopPeriod = backstopPeriod;
        connectionString = database.Database.GetConnectionString()!;
        var collection = new ServiceCollection();
        AddWorkflowStore(collection);
        services = collection.BuildServiceProvider();
    }

    public BackendTestCluster Cluster { get; private set; } = null!;

    public RunSignals Signals { get; } = new();

    public RecordingAuditSink Audit { get; } = new();

    public IWorkflowMetrics Metrics { get; } = Substitute.For<IWorkflowMetrics>();

    public RecordingLoggerProvider Logs { get; } = new();

    public IMachineRunStore Store => services.GetRequiredService<IMachineRunStore>();

    public IGrainFactory Grains => Cluster.Silos[0].Grains;

    public static async Task<WorkflowGrainWorld> StartAsync(
        TimeSpan? backstopPeriod = null, Func<IMachineRunStore, IMachineRunStore>? siloStore = null)
    {
        var world = new WorkflowGrainWorld(await TestDbContextFactory.CreateAsync(), backstopPeriod ?? TimeSpan.FromHours(1));
        world.siloStore = siloStore?.Invoke(world.Store);
        world.Cluster = await BackendTestCluster.StartAsync(2, world.Setup());
        return world;
    }

    public SiloSetup Setup(Action<ISiloBuilder>? extend = null) => new()
    {
        Loggers = new LoggerFactory([Logs]),
        Services = collection =>
        {
            AddWorkflowStore(collection);
            collection.AddSingleton(Signals);
            collection.AddBackendSiloService<RunSignals>();
            collection.AddSingleton<WorkflowRunCalls>();
            collection.AddBackendSiloService<WorkflowRunCalls>();
            collection.AddWorkflowGrains();
            if (siloStore is not null)
            {
                collection.AddSingleton(siloStore);
            }
        },
        Silo = silo =>
        {
            silo.Services.PostConfigure<GrainTypeOptions>(options => options.Classes.RemoveWhere(
                type => typeof(IWorkflowRunGrain).IsAssignableFrom(type) && type != typeof(RecordingRunGrain)
                    || type == typeof(RecordingWorkflowGrain)));
            silo.Services.Configure<WorkflowGrainOptions>(options => options.BackstopPeriod = backstopPeriod);
            silo.AddWorkflowRunStop();
            extend?.Invoke(silo);
        },
    };

    public IWorkflowGrain Workflow(Guid workflowId) => Grains.GetGrain<IWorkflowGrain>(workflowId);

    public Task TickAsync(Guid workflowId) =>
        Workflow(workflowId).AsReference<IRemindable>().ReceiveReminder(Backstop, default);

    public Task<long> ReminderCountAsync() => Cluster.StoredReminderCountAsync(Backstop);

    public async Task<Guid> CreateWorkflowAsync(
        WorkflowMode mode,
        int maxConcurrentRuns = 1,
        int maxQueuedRuns = 10,
        WorkflowOverflowBehavior overflow = WorkflowOverflowBehavior.Drop)
    {
        var workflowId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        db.Workflows.Add(new Workflow(workflowId, $"workflow-{workflowId:N}", null, Owner, now));
        await db.SaveChangesAsync();
        await db.Workflows.Where(workflow => workflow.Id == workflowId).ExecuteUpdateAsync(set => set
            .SetProperty(workflow => workflow.Mode, mode)
            .SetProperty(workflow => workflow.MaxConcurrentRuns, maxConcurrentRuns)
            .SetProperty(workflow => workflow.MaxQueuedRuns, maxQueuedRuns)
            .SetProperty(workflow => workflow.OverflowBehavior, overflow));
        return workflowId;
    }

    public async Task<Guid> AdmitAsync(Guid workflowId)
    {
        var admission = await AdmissionAsync(workflowId);
        await Store.AdmitAsync(admission);
        return admission.ExecutionId;
    }

    public async Task<WorkflowRunStart> NewRunAsync(Guid workflowId, bool debugged = false) =>
        WorkflowRunStart.Of(await AdmissionAsync(workflowId), debugged);

    private async Task<MachineRunAdmission> AdmissionAsync(Guid workflowId)
    {
        var versionId = Guid.NewGuid();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            var number = await db.WorkflowVersions.CountAsync(version => version.WorkflowId == workflowId) + 1;
            db.WorkflowVersions.Add(new WorkflowVersion(
                versionId, workflowId, number, "{}", null, null, Owner, DateTimeOffset.UtcNow, isPublished: true));
            await db.SaveChangesAsync();
        }

        var clock = TimeProvider.System;
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };
        var standard = new ServiceCollection().AddStandardWorkflowBlocks().BuildServiceProvider().GetServices<IWorkflowBlockFactory>();
        var blocks = new RegisteredWorkflowBlocks(standard.Append(new RecordingBlock(new RecordingLedger(), idempotent: true)));
        var compiled = MachineCompiledWorkflow.Compile(
            MachineGraphs.Chain(new GraphStep("a", "recording")),
            new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty, null, null, workflowId, versionId);
        var linked = await compiled.LinkStartAsync(
            MachineLinkGates.AllowAll, new MachineLinkStartChecks(blocks, options, clock.GetUtcNow()), CancellationToken.None);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compiled.Compilation);
        var started = MachineCore.Start(
            linked,
            runner.PolicyFor(linked.Program),
            new MachineRunStart(Guid.NewGuid(), Owner, new Dictionary<string, object?>(), null, null, [], null, null),
            clock.GetUtcNow());
        return MachineRunAdmissions.Of(
            started, new MachineRunColumns(Owner, null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true));
    }

    public async Task<MachineRunRow?> RowAsync(Guid executionId) => (await Store.FindAsync(executionId))?.Row;

    public async Task<bool> HistoryOpenedAsync(Guid executionId)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()
            .WorkflowExecutionLogs.AnyAsync(log => log.Id == executionId);
    }

    public Task FinishAsync(Guid executionId) =>
        CommitAsync(executionId, new MachineRunTarget.Finished(MachineRunOutcome.Completed));

    public Task ParkOnSleepAsync(Guid executionId) =>
        CommitAsync(executionId, new MachineRunTarget.Parked(MachineRunParkedKind.Sleep, []));

    public async ValueTask DisposeAsync()
    {
        await Cluster.DisposeAsync();
        await services.DisposeAsync();
        await database.DisposeAsync();
    }

    private async Task CommitAsync(Guid executionId, MachineRunTarget target)
    {
        var snapshot = (await Store.FindAsync(executionId))!;
        var result = await Store.CommitAsync(new MachineRunCommit(
            executionId, snapshot.Row.Revision, snapshot.Image, target, null, DateTimeOffset.UtcNow));
        if (result is not MachineRunCommitResult.Committed)
        {
            throw new InvalidOperationException($"Run {executionId} was not committed: {result}.");
        }
    }

    private void AddWorkflowStore(IServiceCollection collection)
    {
        collection.AddLogging(logging => logging.AddProvider(Logs));
        collection.AddWorkflows(workflows =>
            {
                workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString));
                workflows.Seams.Store.Use<StateWorkflowStore>(ServiceLifetime.Scoped);
            })
            .AddPostgreSqlSchema();
        collection.AddSingleton<IConfigView<WorkflowDefinitionState>>(new StoredWorkflowDefinitions(connectionString));
        collection.AddSingleton<PublishedWorkflowVersions>();
        collection.AddSingleton(Metrics);
        collection.AddScoped<IWorkflowAuditSink>(_ => Audit);
    }
}
