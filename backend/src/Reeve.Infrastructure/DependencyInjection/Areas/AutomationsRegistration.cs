using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterTriggerRuns(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<TriggerRunOptions>()
            .Bind(configuration.GetSection(TriggerRunOptions.SectionName))
            .ValidateAnnotations<TriggerRunOptions, TriggerRunOptionsAnnotationsValidator>(TriggerRunOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<Reeve.Infrastructure.Automations.TriggerRunDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Automations.TriggerRunDispatcher>());
    }

    private static void RegisterWorkflowOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<WorkflowOptions>()
            .Bind(configuration.GetSection(WorkflowOptions.SectionName))
            .ValidateAnnotations<WorkflowOptions, WorkflowOptionsAnnotationsValidator>(WorkflowOptions.SectionName)
            .Validate(options => options.MaxPayloadValueBytes > 0, "MaxPayloadValueBytes must be greater than 0")
            .ValidateOnStart();

        services
            .AddOptions<AutomationFreshnessOptions>()
            .Bind(configuration.GetSection(AutomationFreshnessOptions.SectionName));
    }

    private static void RegisterAutomations(IServiceCollection services)
    {
        services.AddSingleton<Automations.IWorkflowScriptingStartGate, Automations.WorkflowScriptingStartGate>();
        services.AddSingleton<Automations.IRetiringBlocksStartGate, Automations.RetiringBlocksStartGate>();
        services.AddSingleton<IScriptHostServicesFactory, ScriptHostServicesFactory>();
        services.AddSingleton<IWebhookTriggerService, WebhookTriggerService>();
        services.AddSingleton<Reeve.Infrastructure.Automations.IWorkflowDebugStarts, Reeve.Infrastructure.Automations.WorkflowDebugStarts>();
        services.AddScoped<IWebhookManagementService, WebhookManagementService>();
        services.AddWorkflowBlockRegistry();
        services.AddSingleton<TriggerPluginRegistry>(sp =>
        {
            var diRegistrations = sp.GetServices<ITriggerPluginRegistration>();
            var factories = sp.GetServices<ITriggerPluginFactory>();
            return new TriggerPluginRegistry(factories, diRegistrations);
        });
        services.AddSingleton(sp => new TriggerConfigProtector(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            () => sp.GetRequiredService<TriggerPluginRegistry>(),
            sp.GetRequiredService<ILogger<TriggerConfigProtector>>(),
            sp.GetRequiredService<IKnownSecretRegistry>()));
        services.AddScoped<WorkflowService>();
        services.AddScoped<IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<Reeve.PluginAbstractions.Automations.IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<IWorkflowBundleService, WorkflowBundleService>();
        services.AddScoped<WorkflowDraftPublisher>();
        services.AddScoped<IAutomationFolderService, AutomationFolderService>();
        services.AddScoped<Reeve.Application.Scenes.ISceneService, SceneService>();
        services.AddScoped<Reeve.PluginAbstractions.Automations.ISceneService>(sp => sp.GetRequiredService<Reeve.Application.Scenes.ISceneService>() as SceneService ?? throw new InvalidOperationException("SceneService not registered."));
        services.AddScoped<IAutomationService, AutomationService>();
        services.AddScoped<Reeve.Application.Automations.IPropertyTargetDeviceTypes, Automations.PropertyTargetDeviceTypes>();
        services.AddSingleton(sp => new Cluster.WindowClaim(
            sp.GetRequiredService<Reeve.Cluster.Redis.IRedisClaims>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
            sp.GetRequiredService<ILogger<Cluster.WindowClaim>>()));
        services.AddSingleton(sp => new Cluster.HolderWindowClaim(
            new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
            sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
            sp.GetRequiredService<ILogger<Cluster.HolderWindowClaim>>()));
        services.AddSingleton<Reeve.Application.Abstractions.ICooldownGate>(sp =>
            new Reeve.Infrastructure.Automations.Triggers.ClusterCooldownGate(sp.GetRequiredService<Cluster.WindowClaim>()));
        services.AddSingleton(sp => new Lazy<Reeve.Application.Abstractions.ICooldownGate>(
            () => sp.GetRequiredService<Reeve.Application.Abstractions.ICooldownGate>()));
        services.AddSingleton(sp => (ReeveWorkflow.Core.Execution.WorkflowEngine)sp.GetRequiredService<IWorkflowEngine>());
        services.AddSingleton<Automations.IWorkflowDeleteAudit>(sp => new Automations.WorkflowDeleteAudit(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<Automations.WorkflowDeleteAudit>>()));
        services.AddSingleton<IWorkflowCoordinators>(sp =>
            new EngineWorkflowCoordinators(sp.GetRequiredService<ReeveWorkflow.Core.Execution.WorkflowEngine>()));
        services.AddSingleton<WorkflowDeletionConvergence>();
        services.AddSingleton<AutomationTriggerReloader>();
        services.AddSingleton<IAutomationTriggerReloader>(sp => sp.GetRequiredService<AutomationTriggerReloader>());
        services.AddSingleton<Automations.Triggers.ITriggerStateCondition, Automations.Triggers.StateChangeStateCondition>();
        services.AddSingleton<Automations.Triggers.TriggerStateConditionRegistry>();
        services.AddSingleton<Automations.IWorkflowOwnerDeviceView, Automations.WorkflowOwnerDeviceView>();
        services.AddSingleton<Automations.AutomationTriggerMatchGate>();
        services.AddKeyedSingleton<TimeProvider>("trigger-start", TimeProvider.System);
        services.AddSingleton<Reeve.Infrastructure.Automations.ITriggerSyncSource, Reeve.Infrastructure.Automations.GenerationTriggerSyncSource>();
        services.AddSingleton<Reeve.Infrastructure.Automations.TriggerSyncRunner>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.TriggerHostOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.TriggerHostOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddHostedService<Reeve.Infrastructure.Automations.FeedDrivenTriggerHostedService>();

        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>();
        services.AddSingleton<Reeve.Application.Workflows.IWorkflowExecutionStateStore>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>());

        services.AddSingleton<Reeve.Application.Workflows.IStrandedJournalEntryStore,
            Reeve.Infrastructure.Workflows.StrandedJournalEntryStore>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowJournalReconciler>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowRunCanceller>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowExecutionRuns>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowActiveRuns>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.WorkflowJournalReconcileOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.WorkflowJournalReconcileOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
    }

    private static void RegisterAutomationPlugins(IServiceCollection services)
    {
        services.AddStandardWorkflowBlocks(blocks =>
        {
            blocks.Override<Automations.Blocks.SsrfGuardedHttpRequestBlockFactory>("HttpRequest");
            blocks.Override<Automations.Blocks.AuthorizingSubWorkflowBlockFactory>("SubWorkflow");
        });
        services.AddSingleton<IWorkflowBlockRegistration>(_ => new BuiltInWorkflowBlocks(TimeProvider.System));
        services.AddSingleton<ITriggerPluginRegistration, BuiltInAutomationPlugins>();
    }
}
