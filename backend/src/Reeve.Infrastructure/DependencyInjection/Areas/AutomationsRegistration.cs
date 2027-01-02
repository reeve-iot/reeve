using Reeve.Infrastructure.Devices.MissingReferences;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Scenes;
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
        services.AddWorkflowBlockRegistry();
        services.AddScoped<WorkflowExpressionNames>();
        services.AddScoped<WorkflowService>();
        services.AddScoped<IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<Reeve.PluginAbstractions.Automations.IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<IWorkflowBundleService, WorkflowBundleService>();
        services.AddScoped<WorkflowDraftPublisher>();
        services.AddScoped<Automations.WorkflowSettlements>();
        services.AddScoped<IAutomationFolderService, AutomationFolderService>();
        services.AddScoped<Reeve.Application.Scenes.ISceneService, SceneService>();
        services.AddScoped<Reeve.PluginAbstractions.Automations.ISceneService>(sp => sp.GetRequiredService<Reeve.Application.Scenes.ISceneService>() as SceneService ?? throw new InvalidOperationException("SceneService not registered."));
        services.AddSingleton<HeldObjects>();
        services.AddScoped<IAutomationService, AutomationService>();
        services.AddScoped<Reeve.Application.Automations.IPropertyTargetDeviceTypes, Automations.PropertyTargetDeviceTypes>();
        services.AddTriggerCatalogue();
        services.AddTriggerMarks();
        services.AddScoped<Plugins.IEnabledPlugins, Plugins.EnabledPlugins>();
        services.AddAutomationClock();
        services.AddWebhooks();
        services.AddLocations();

        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowRunCanceller>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowExecutionRuns>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowActiveRuns>();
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
