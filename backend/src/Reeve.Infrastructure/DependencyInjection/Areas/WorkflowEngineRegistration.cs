using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Secrets;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterWorkflowDebugAndHistory(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<DebugOptions>()
            .Bind(configuration.GetSection(DebugOptions.SectionName))
            .ValidateAnnotations<DebugOptions, DebugOptionsAnnotationsValidator>(DebugOptions.SectionName)
            .ValidateOnStart();
        services.AddOptions<ReeveWorkflow.Debug.WorkflowDebugOptions>().Configure<IOptions<DebugOptions>>(
            (target, source) =>
            {
                target.SnapshotRetentionDays = source.Value.SnapshotRetentionDays;
                target.OrphanedSessionTimeoutSeconds = source.Value.OrphanedSessionTimeoutSeconds;
            });

        services.AddSingleton<Automations.Seams.ReeveWorkflowClock>();

        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        ReeveWorkflow.Debug.WorkflowDebugServiceCollectionExtensions.AddWorkflowDebug(
            services,
            clock: sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>(),
            seams: debug =>
            {
                debug.Notifier.Use<Automations.Seams.ReeveWorkflowDebugNotifier>();
                debug.BlobStore.Use<Automations.Seams.ReeveWorkflowDebugBlobStore>();
            });

        services.TryAddSingleton<Reeve.Application.Automations.IWorkflowDebugNotifier,
            Reeve.Infrastructure.Automations.NullWorkflowDebugNotifier>();
        ReeveWorkflow.History.WorkflowHistoryServiceCollectionExtensions.AddWorkflowRetention(services, options =>
        {
            var configured = ReadWorkflowOptions(configuration);
            options.Versions = new ReeveWorkflow.History.WorkflowVersionRetentionOptions
            {
                MaxVersionsPerWorkflow = configured.Retention.MaxVersionsPerWorkflow,
                RetentionDays = configured.Retention.RetentionDays,
            };
            options.ExecutionHistory = new ReeveWorkflow.History.WorkflowExecutionHistoryRetentionOptions
            {
                RetentionDays = configured.ExecutionHistory.RetentionDays,
                DeleteBatchSize = configured.ExecutionHistory.DeleteBatchSize,
                MaxDeletesPerSweep = configured.ExecutionHistory.MaxDeletesPerSweep,
                SweepIntervalHours = configured.ExecutionHistory.SweepIntervalHours,
                MaxSweepSeconds = configured.ExecutionHistory.MaxSweepSeconds,
            };
        }, sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        services.AddSingleton<Reeve.Application.Automations.IWorkflowSuspensionService,
            Reeve.Infrastructure.Automations.WorkflowSuspensionService>();
        services.AddSingleton<Automations.Seams.ReeveWorkflowWakeSource>();
        services.AddHostedService<Automations.Seams.ReeveWorkflowPredicateWakeFeed>();
    }

    internal static IServiceCollection AddWorkflowBlockRegistry(this IServiceCollection services) =>
        services.AddSingleton<WorkflowBlockRegistry>(sp => new WorkflowBlockRegistry(
            sp.GetServices<IWorkflowBlockFactory>(),
            sp.GetServices<IWorkflowBlockRegistration>(),
            sp.GetRequiredService<Reeve.Application.Configuration.IDeploymentCapabilities>().IsOn(Reeve.Application.Configuration.CapabilitySwitches.CSharpScripting),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkflowBlockRegistry>()));

    internal static IServiceCollection AddWorkflowBlockFacadeScope(this IServiceCollection services) =>
        services.AddScoped<Automations.Seams.WorkflowBlockFacadeScope>();

    internal static readonly ReeveWorkflow.Core.Model.WorkflowSuspensionKind[] WakerKinds =
    [
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitTemplate,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Sleep,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.SubWorkflow,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Predicate
    ];

    private static void RegisterWorkflowEngine(IServiceCollection services, IConfiguration configuration, string boundConnectionString)
    {
        var replicaId = Reeve.Infrastructure.Cluster.ReplicaIdResolver.Require(configuration);
        RefuseAReplicaIdNoColumnHolds(replicaId);
        services.AddSingleton<Reeve.Infrastructure.Cluster.IReplicaIdentity>(
            new Reeve.Infrastructure.Cluster.ReplicaIdentity(replicaId));

        services.AddWorkflows(workflows =>
        {
            foreach (var expressionNamespace in Automations.ReeveExpressionNamespaces.All)
                workflows.Defaults.ExpressionNamespaces.Add(expressionNamespace);
            workflows.Defaults.IsMultiReplica = true;
            workflows.Defaults.ReplicaId = replicaId;
            workflows.Defaults.SignalChannels.RestartCancel = Reeve.Application.Abstractions.ClusterChannels.WorkflowRestartCancel;
            workflows.Defaults.SignalChannels.DebugCommands = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommands;
            workflows.Defaults.SignalChannels.DebugBreakpoints = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugBreakpoints;
            workflows.Defaults.SignalChannels.DebugCommandAcks = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommandAcks;
            workflows.Defaults.Tracing.ActivitySourceName =
                Reeve.Application.Abstractions.WorkflowTelemetryNames.ActivitySource;
            workflows.ConfigureDbContext(options => options.UseNpgsql(boundConnectionString, npgsqlOptions =>
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30)));

            workflows.Seams.Metrics.Use<Automations.Seams.ReeveWorkflowMetrics>();
            workflows.Seams.NodeObserver.Use(
                sp => sp.GetRequiredService<Reeve.Application.Automations.IWorkflowExecutionNotifier>());
            workflows.Seams.AuditSink.Use<Automations.Seams.ReeveWorkflowAuditSink>(ServiceLifetime.Scoped);
            workflows.Seams.Authorization.Use<Automations.Seams.ReeveWorkflowAuthorization>(ServiceLifetime.Scoped);
            workflows.Seams.StartAdmission.Use(
                sp => new Automations.ReeveWorkflowStartAdmission(
                sp.GetRequiredService<Automations.IWorkflowEnabledGate>(), sp.GetRequiredService<Automations.IWorkflowScriptingStartGate>(),
                sp.GetRequiredService<Automations.IRetiringBlocksStartGate>()));
            workflows.Seams.NodeValidator.Use<Automations.Seams.ReeveWorkflowNodeValidator>();
            workflows.Seams.StartArgumentValidator.Use<Automations.Seams.ReeveWorkflowStartArgumentValidator>();
            workflows.Seams.ExecutionGate.Use(sp => new Automations.Seams.ReeveWorkflowExecutionGate(
                sp.GetRequiredService<Reeve.Application.Bootstrap.ISafeModeState>()));
            workflows.Seams.Blocks.Use(sp => sp.GetRequiredService<Automations.WorkflowBlockRegistry>());
            workflows.Seams.RunSlotGate.Use(sp => new Automations.Seams.ReeveRunSlotGate(
                sp.GetRequiredService<Reeve.Infrastructure.Cluster.Mutex.ClusterMutexProvider>(),
                sp.GetRequiredService<Reeve.Cluster.IReplicaPhase>(),
                sp.GetRequiredService<ILogger<Automations.Seams.ReeveRunSlotGate>>()));
            workflows.Seams.RunStateStore.Use(sp =>
                sp.GetRequiredService<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>());
            workflows.Seams.RunRecoveryStore.Use(sp =>
                new Reeve.Infrastructure.Workflows.ReeveWorkflowRunRecoveryStore(
                    sp.GetRequiredService<IServiceScopeFactory>()));
            workflows.Defaults.ResolveTimeZoneAsync = (services, cancellationToken) =>
                Automations.Seams.ReeveHomeTimeZone.ResolveAsync(
                    services.GetRequiredService<Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider>(),
                    services.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory),
                    cancellationToken);
            workflows.Seams.BlockSandbox.Use<Automations.Seams.ReeveWorkflowBlockSandbox>();
            services.AddWorkflowBlockFacadeScope();
            workflows.Defaults.AuditTransitions = ReadWorkflowOptions(configuration).Engine.AuditTransitions;
            workflows.Defaults.DurableSleepBlockTypeIds.Add("WaitForDuration");
            workflows.Seams.SuspensionStore.Use(sp => new Automations.Seams.ReeveWorkflowSuspensionStore(
                sp.GetRequiredService<Reeve.Application.Automations.IWorkflowSuspensionService>(),
                new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionStore(
                    sp.GetRequiredService<IServiceScopeFactory>(), Automations.ReeveExpressionNamespaces.All)));
            workflows.Seams.SuspensionWakeSource.Use(
                sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowWakeSource>());
            workflows.Seams.FireDedup.Use(sp => new Automations.Seams.ReeveWorkflowFireDedup(
                sp.GetRequiredService<Cluster.WindowClaim>(), sp.GetRequiredService<Cluster.HolderWindowClaim>()));
            workflows.Seams.RunLockProvider.Use(
                sp => new Automations.Seams.ClusterWorkflowRunLockProvider(
                    sp.GetRequiredService<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>()));
            workflows.Seams.ClusterSignal.Use(sp => new Automations.Seams.MeteredWorkflowClusterSignal(
                new ReeveWorkflow.Redis.RedisWorkflowClusterSignal(
                    sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
                    sp.GetRequiredService<ReeveWorkflow.Core.Hosting.WorkflowClusterIdentity>(),
                    sp.GetRequiredService<ILogger<ReeveWorkflow.Redis.RedisWorkflowClusterSignal>>()),
                sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>()));

            foreach (var record in Automations.ReevePortTypes.All)
                workflows.Seams.PortTypes.Add(record);
        })
        .AddPostgreSqlSchema()
        .AddWorkflowEngine(engine =>
        {
            var options = ReadWorkflowOptions(configuration);
            engine.TraceMode = options.TraceMode;
            engine.MaxPayloadValueBytes = options.MaxPayloadValueBytes;
            engine.SleepPollInterval = TimeSpan.FromSeconds(options.Engine.CancellationPollSeconds);
            engine.LoggerCategory = Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory;
            engine.Recovery.Enabled = true;
            engine.Recovery.AbandonedAfter = Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore.AbandonedAfter;
            engine.Recovery.SweepInterval = TimeSpan.FromSeconds(options.Engine.ResumeIntervalSeconds);
            engine.Recovery.BatchSize = options.Engine.ResumeMaxBatch;
            engine.Recovery.GiveUpOnRefusalAfter =
                TimeSpan.FromSeconds(options.Engine.RefusedReplayGiveUpAfterSeconds);
            engine.HandOverRunsOnStop = true;
            engine.DurableSleep.ParkWhenAtLeast = options.Engine.DurableSleepParkWhenAtLeastSeconds is { } parkSeconds
                ? TimeSpan.FromSeconds(parkSeconds)
                : null;
            engine.Waker = engine.Waker with
            {
                Enabled = true,
                Kinds = [.. WakerKinds],
                PollInterval = TimeSpan.FromSeconds(options.WaitPollIntervalSeconds)
            };
            engine.DefaultContainerTimeoutSeconds = options.Engine.ContainerTimeoutSeconds;
            engine.RetryOnlyIdempotentBlocks = options.Engine.RetryOnlyIdempotentBlocks;
            engine.FireDedupWindow = TimeSpan.FromSeconds(options.Engine.FireDedupWindowSeconds);
        })
        .AddWorkflowEditor(editor =>
            editor.Transaction.Use<Automations.Seams.ReeveWorkflowEditorTransaction>(ServiceLifetime.Scoped));

        services.AddSingleton<Automations.Seams.IWorkflowWriteLog, Automations.Seams.ChangeLogWorkflowWriteLog>();

        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec, WorkflowSecretCodec>();

        services.AddScoped<Automations.IWorkflowEnabledStates, Automations.EfWorkflowEnabledStates>();
        services.AddSingleton<Automations.IWorkflowEnabledGate, Automations.WorkflowEnabledGate>();

        services.AddSingleton(new ReeveWorkflow.EntityFrameworkCore.WorkflowSuspensionOptions
        {
            MaxStatePayloadBytes = Automations.WorkflowSuspensionService.MaxPayloadBytes
        });

        services.AddSingleton<ReeveWorkflow.EntityFrameworkCore.IWorkflowDbContextConfigurator,
            Persistence.WorkflowContextInterceptors>();
    }

    private static WorkflowOptions ReadWorkflowOptions(IConfiguration configuration)
    {
        try
        {
            return configuration.GetSection(WorkflowOptions.SectionName).Get<WorkflowOptions>() ?? new();
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new InvalidOperationException(
                $"The '{WorkflowOptions.SectionName}' configuration section cannot be used: {e.Message}", e);
        }
    }
}
