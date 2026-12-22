using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterDeviceIngest(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<TelemetryIngestOptions>()
            .Bind(configuration.GetSection(TelemetryIngestOptions.SectionName))
            .Validate(
                o => o.SourceTimeWindow > TimeSpan.Zero && o.SourceTimeWindow <= TimeSpan.FromDays(1),
                "TelemetryIngest:SourceTimeWindow must be greater than zero and at most one day.")
            .Validate(
                o => o.CopyDedupWindow > TimeSpan.Zero && o.CopyDedupWindow <= TimeSpan.FromMinutes(1),
                "TelemetryIngest:CopyDedupWindow must be greater than zero and at most one minute.")
            .Validate(
                o => o.CopyClaimCommitWindow >= o.CopyDedupWindow && o.CopyClaimCommitWindow <= TimeSpan.FromHours(1),
                "TelemetryIngest:CopyClaimCommitWindow must be at least CopyDedupWindow and at most one hour.")
            .ValidateOnStart();

        services
            .AddOptions<DeviceIngestOptions>()
            .Bind(configuration.GetSection(DeviceIngestOptions.SectionName))
            .Validate(
                o => o.BatchWindow >= TimeSpan.Zero && o.BatchWindow <= TimeSpan.FromMilliseconds(500),
                "DeviceIngest:BatchWindow must be between zero and 500 milliseconds.")
            .Validate(
                o => o.QueueBudgetsAreValid(),
                "DeviceIngest queue byte budgets and item overhead must be positive, with process and realtime budgets at least the sink budget and item overhead plus a minimal item within the sink budget.")
            .ValidateOnStart();

        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestQueueBudget>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.RealtimePushQueueBudget>();
    }

    private static void RegisterOnboardingOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<Reeve.Infrastructure.Onboarding.OnboardingSessionOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Onboarding.OnboardingSessionOptions.SectionName));
        services
            .AddOptions<Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions.SectionName));
    }

    private static void RegisterDeviceFeeds(IServiceCollection services)
    {
        services.AddSingleton<InfrastructureDeviceStateFeed>();
        services.AddSingleton<IDeviceStateFeed>(sp => sp.GetRequiredService<InfrastructureDeviceStateFeed>());
        services.AddSingleton<InfrastructureUserLocationFeed>();
        services.AddSingleton<IUserLocationFeed>(sp => sp.GetRequiredService<InfrastructureUserLocationFeed>());
        services.AddSingleton(sp => new Lazy<IUserLocationFeed>(() => sp.GetRequiredService<IUserLocationFeed>()));
        services.AddSingleton<InfrastructureTypedDeviceStateFeed>();
        services.AddSingleton<ITypedDeviceStateFeed>(sp => sp.GetRequiredService<InfrastructureTypedDeviceStateFeed>());
        services.AddSingleton<InfrastructureDeviceEventFeed>();
        services.AddSingleton<IDeviceEventFeed>(sp => sp.GetRequiredService<InfrastructureDeviceEventFeed>());
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher(
            sp.GetRequiredService<InfrastructureDeviceEventFeed>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher>>(),
            "Host"));
    }

    private static void RegisterDeviceOnboarding(IServiceCollection services)
    {
        services.AddScoped<Reeve.Application.Onboarding.IOnboardingSessionStore, Reeve.Infrastructure.Onboarding.OnboardingSessionStore>();
        services.AddScoped<Reeve.Application.Onboarding.IOnboardingCorrelationService, Reeve.Infrastructure.Onboarding.OnboardingCorrelationService>();
        services.AddScoped<Reeve.Application.Onboarding.IDeviceOnboardingService, Reeve.Infrastructure.Onboarding.DeviceOnboardingService>();
        services.AddReeveJob<Reeve.Infrastructure.Onboarding.OnboardingSessionMaintenanceJob>(Reeve.Infrastructure.Onboarding.OnboardingSessionMaintenanceJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
    }

    private static void RegisterDeviceModels(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<DeviceService>();
        services.AddScoped<IDeviceModelFindingStore, EfDeviceModelFindingStore>();
        services.AddScoped<IDeviceModelFindingQuery, EfDeviceModelFindingQuery>();
        services.AddScoped<IDeviceModelFindingVisibility, DeviceModelFindingVisibility>();
        services.AddScoped<IDeviceModelEventQuery, EfDeviceModelEventQuery>();
        services.AddScoped<IDeviceReferenceSource, AutomationTriggerReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, AutomationInputReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, SceneActionReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, WorkflowReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, ChannelLabelReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, Reeve.Infrastructure.BabyMonitor.BabyMonitorProfileReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, Reeve.Infrastructure.Utility.UtilityMeterReferenceSource>();
        services.AddScoped<IDeviceModelRevalidator, DeviceModelRevalidator>();
        services.AddScoped<IDeviceModelAlerts, DeviceModelAlerts>();
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptions>, Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptions>()
            .Bind(configuration.GetSection("DeviceModel")).ValidateOnStart();
        services.AddDeviceModelGate();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.IDeviceModelRedescribeSourceResolver,
            Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRedescribeSourceResolver>();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.RedescribeJobHandler>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceRediscoveryService,
            Reeve.Infrastructure.Devices.ModelChanges.DeviceRediscoveryService>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelCollapseHandler,
            Reeve.Infrastructure.Devices.ModelChanges.CollapseJobHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory, Reeve.Infrastructure.Plugins.Repairs.PluginIssueRegistryFactory>();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.ICollapseStuckFacts, Reeve.Infrastructure.Devices.ModelChanges.EfCollapseStuckFacts>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.ICollapseStuckAlerts, Reeve.Infrastructure.Devices.ModelChanges.CollapseStuckAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.MissingReferenceAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersFacts,
            Reeve.Infrastructure.Devices.MissingReferences.EfDeviceKeptForMetersFacts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersAlerts,
            Reeve.Infrastructure.Devices.MissingReferences.DeviceKeptForMetersAlerts>();
        services.AddScoped<Reeve.Infrastructure.Automations.Triggers.SunTriggerLocationAlert>();
        services.AddScoped<Reeve.Infrastructure.Automations.ScriptPluginAlert>();
        services.AddScoped<Reeve.Infrastructure.Automations.ITriggerArmAlertFacts, Reeve.Infrastructure.Automations.EfTriggerArmAlertFacts>();
        services.AddScoped<Reeve.Infrastructure.Automations.TriggerArmAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceAutomations>();
        services.AddSingleton<Reeve.Infrastructure.Devices.MissingReferences.IRemovedDeviceRunCheck,
            Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceRunCheck>();
        services.AddSingleton<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceSignal>();
        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceCapture(
                sp.GetRequiredService<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceSignal>()));
        services.AddHostedService<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceStopWorker>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelRedescribeHandler,
            Reeve.Infrastructure.Devices.ModelChanges.RedescribeJobHandler>();
        services.AddHostedService<Reeve.Infrastructure.Devices.ModelChanges.RedescribeRelayHandler>();
        services.AddHostedService<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobWorker>();
        services.AddReeveJob<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRetentionJob>(Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRetentionJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.RetiredDevicePurger>();
        services.TryAddScoped<IDeviceModelFindingDeltaNotifier, NoOpDeviceModelFindingDeltaNotifier>();
        services.AddScoped<IDeviceService>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<Reeve.PluginAbstractions.Devices.IDeviceService>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
    }

    private static void RegisterTelemetryLastValues(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>(sp =>
            new Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore(
                new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                    () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
                sp.GetRequiredService<ISystemClock>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>>(),
                sp.GetService<Reeve.Application.Telemetry.DomainMetrics>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.ITelemetryLastValueStore>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>());
    }

    private static void RegisterDeviceServices(IServiceCollection services)
    {
        services.AddScoped<IPrivilegedDeviceCommandDispatcher>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<ICommandAssignmentPreflight>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<ISourceTargetedCommandDispatcher>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<IPhysicalDeviceService, PhysicalDeviceService>();
        services.AddScoped<IDeviceEventLogQueryService, DeviceEventLogQueryService>();
        services.AddSingleton<Reeve.Infrastructure.Devices.Reconciling.InstalledDeviceState>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestViewPending>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestViewCache>();
        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Plugins.DeviceIngestViewInvalidationInterceptor(
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceIngestViewPending>(),
                () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceIngestViewCache>()));
        services.AddScoped<ILogicalDeviceService, LogicalDeviceService>();
        services.AddSingleton<IInstanceSourceReader, EfInstanceSourceReader>();
        services.AddSingleton<ISourceRemovalNotifier>(sp => new SourceRemovalNotifier(
            sp.GetRequiredService<IPluginInstanceManager>(), sp.GetRequiredService<IInstanceSourceReader>(),
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), TimeProvider.System,
            sp.GetRequiredService<ILogger<SourceRemovalNotifier>>()));
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddScoped<IPluginInstanceOutage, PluginInstanceOutage>();
        services.AddReeveJob<CommandCleanupJob>(CommandCleanupJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<IDeviceHistorySweepSignal>(sp => new DeviceHistorySweepSignal(TimeProvider.System, sp.GetRequiredService<IClusterBus>()));
        services.AddScoped<IDeviceHistoryStore, DeviceHistoryStore>();
        services.AddReeveJob<DeviceHistoryOrphanSweepJob>(DeviceHistoryOrphanSweepJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
    }

    private static void RegisterRealtimeFallbacks(IServiceCollection services)
    {
        services.TryAddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.TryAddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
    }

    public static IServiceCollection AddDeviceModelGate(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelJobStore, Reeve.Infrastructure.Devices.ModelChanges.EfDeviceModelJobStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelGate, Reeve.Infrastructure.Devices.ModelChanges.DeviceModelGate>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceRehomeAnnouncer, Reeve.Infrastructure.Devices.ModelChanges.DeviceRehomeAnnouncer>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceExposureAnnouncer, Reeve.Infrastructure.Devices.ModelChanges.DeviceExposureAnnouncer>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IWorkflowDraftRewriter, Reeve.Infrastructure.Devices.ModelChanges.WorkflowDraftRewriter>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IWorkflowInputDeclarations, Reeve.Infrastructure.Devices.ModelChanges.WorkflowInputDeclarations>();
        services.AddSingleton<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobSignal>();
        services.AddSingleton<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(sp => sp.GetRequiredService<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobSignal>());
        return services;
    }
}
