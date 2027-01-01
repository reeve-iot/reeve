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
        services.AddSingleton<Automations.Seams.ReeveWorkflowClock>();

        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        services.TryAddSingleton<Reeve.Application.Automations.IWorkflowDebugNotifier,
            Reeve.Infrastructure.Automations.NullWorkflowDebugNotifier>();
        services.AddSingleton<ReeveWorkflow.Core.Hosting.IWorkflowLeaderGate, Automations.Seams.ClusterWorkflowLeaderGate>();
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
                ValueRetentionDays = configured.ExecutionHistory.ValueRetentionDays,
                DeleteBatchSize = configured.ExecutionHistory.DeleteBatchSize,
                MaxDeletesPerSweep = configured.ExecutionHistory.MaxDeletesPerSweep,
                SweepIntervalHours = configured.ExecutionHistory.SweepIntervalHours,
                MaxSweepSeconds = configured.ExecutionHistory.MaxSweepSeconds,
            };
        }, sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        services.AddHostedService<Reeve.Infrastructure.Workflows.Waking.WorkflowRunPropertyWakeFeed>();
    }

    internal static IServiceCollection AddWorkflowBlockRegistry(this IServiceCollection services) =>
        services.AddSingleton<WorkflowBlockRegistry>(sp => new WorkflowBlockRegistry(
            sp.GetServices<IWorkflowBlockFactory>(),
            sp.GetServices<IWorkflowBlockRegistration>(),
            sp.GetRequiredService<Reeve.Application.Configuration.IDeploymentCapabilities>().IsOn(Reeve.Application.Configuration.CapabilitySwitches.CSharpScripting),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkflowBlockRegistry>()));

    internal static IServiceCollection AddWorkflowBlockFacadeScope(this IServiceCollection services) =>
        services.AddScoped<Automations.Seams.WorkflowBlockFacadeScope>();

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
            workflows.ConfigureDbContext(options => options.UseNpgsql(boundConnectionString, npgsqlOptions =>
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30)));

            workflows.Seams.Store.Use<Workflows.Reconciling.StateWorkflowStore>(ServiceLifetime.Scoped);
            workflows.Seams.Metrics.Use<Automations.Seams.ReeveWorkflowMetrics>();
            workflows.Seams.AuditSink.Use<Automations.Seams.ReeveWorkflowAuditSink>(ServiceLifetime.Scoped);
            workflows.Seams.Authorization.Use<Automations.Seams.ReeveWorkflowAuthorization>(ServiceLifetime.Scoped);
            workflows.Seams.StartAdmission.Use(
                sp => new Automations.ReeveWorkflowStartAdmission(
                sp.GetRequiredService<Automations.IWorkflowEnabledGate>(), sp.GetRequiredService<Automations.IWorkflowScriptingStartGate>(),
                sp.GetRequiredService<Automations.IRetiringBlocksStartGate>()));
            workflows.Seams.NodeValidator.Use<Automations.Seams.ReeveWorkflowNodeValidator>();
            workflows.Seams.StartArgumentValidator.Use<Automations.Seams.ReeveWorkflowStartArgumentValidator>();
            workflows.Seams.Blocks.Use(sp => sp.GetRequiredService<Automations.WorkflowBlockRegistry>());
            workflows.Defaults.ResolveTimeZoneAsync = (services, cancellationToken) =>
                Automations.Seams.ReeveHomeTimeZone.ResolveAsync(
                    services.GetRequiredService<Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider>(),
                    services.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory),
                    cancellationToken);
            workflows.Seams.BlockSandbox.Use<Automations.Seams.ReeveWorkflowBlockSandbox>();
            services.AddWorkflowBlockFacadeScope();
            workflows.Defaults.DurableSleepBlockTypeIds.Add("WaitForDuration");

            foreach (var record in Automations.ReevePortTypes.All)
                workflows.Seams.PortTypes.Add(record);
        })
        .AddPostgreSqlSchema()
        .AddWorkflowEngine(engine =>
        {
            var options = ReadWorkflowOptions(configuration);
            engine.TraceMode = options.TraceMode;
            engine.MaxPayloadValueBytes = options.MaxPayloadValueBytes;
            engine.DefaultContainerTimeoutSeconds = options.Engine.ContainerTimeoutSeconds;
            engine.RetryOnlyIdempotentBlocks = options.Engine.RetryOnlyIdempotentBlocks;
        })
        .AddWorkflowEditor(editor =>
            editor.Transaction.Use<Automations.Seams.ReeveWorkflowEditorTransaction>(ServiceLifetime.Scoped));
        services.AddScoped<Automations.Seams.WorkflowWriteCompanionSlot>();

        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec, WorkflowSecretCodec>();

        services.AddSingleton<Workflows.Reconciling.PublishedWorkflowVersions>();
        services.AddSingleton<Automations.IWorkflowEnabledGate, Automations.WorkflowEnabledGate>();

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
