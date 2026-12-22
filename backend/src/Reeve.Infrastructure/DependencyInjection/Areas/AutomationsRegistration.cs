using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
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
        services.AddSingleton<Reeve.Infrastructure.Automations.IWorkflowDebugStarts, Reeve.Infrastructure.Automations.WorkflowDebugStarts>();
        services.AddWorkflowBlockRegistry();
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
        services.AddSingleton(sp => (ReeveWorkflow.Core.Execution.WorkflowEngine)sp.GetRequiredService<IWorkflowEngine>());
        services.AddSingleton<Automations.IWorkflowDeleteAudit>(sp => new Automations.WorkflowDeleteAudit(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<Automations.WorkflowDeleteAudit>>()));
        services.AddSingleton<IWorkflowCoordinators>(sp =>
            new EngineWorkflowCoordinators(sp.GetRequiredService<ReeveWorkflow.Core.Execution.WorkflowEngine>()));
        services.AddSingleton<WorkflowDeletionConvergence>();
        services.AddTriggerHost();
        services.AddAutomationFires();
        services.AddTriggerCatalogue();
        services.AddTriggerMarks();
        services.AddWebhooks();
        services.AddLocations();

        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>();
        services.AddSingleton<Reeve.Application.Workflows.IWorkflowExecutionStateStore>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>());

        services.AddSingleton<Reeve.Application.Workflows.IStrandedJournalEntryStore,
            Reeve.Infrastructure.Workflows.StrandedJournalEntryStore>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowJournalReconciler>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowRunCanceller>();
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
    }
}
