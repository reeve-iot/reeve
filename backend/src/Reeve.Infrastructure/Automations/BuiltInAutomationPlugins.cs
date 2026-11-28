using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public sealed class BuiltInWorkflowBlocks(IDeploymentCapabilities capabilities) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => new IWorkflowBlockFactory?[]
    {
        new GetDevicesBlockFactory(),
        new GetRoomsBlockFactory(),
        new SetPropertyBlockFactory(),
        new GetPropertyBlockFactory(),
        new WaitForPropertyBlockFactory(),
        new SendNotificationBlockFactory(),
        capabilities.IsOn(CapabilitySwitches.CSharpScripting) ? new CSharpScriptBlockFactory() : null,
        new GetRawDevicePropertyBlockFactory(),
        new SetRawDevicePropertyBlockFactory(),

        new GetCameraMediaUrlBlockFactory(),
        new SendCameraNotificationBlockFactory(),
        new SetHelperValueBlockFactory(),
        new IncrementHelperBlockFactory(),
        new WaitForTriggerBlockFactory(),
        new WaitTemplateBlockFactory(),
        new ActivateSceneBlockFactory(),
    }.OfType<IWorkflowBlockFactory>().ToArray();
}

public sealed class BuiltInAutomationPlugins(
    IDeviceStateFeed stateFeed,
    IDeviceEventFeed eventFeed,
    Lazy<IUserLocationFeed> locationFeed,
    IWebhookTriggerService webhookService,
    IServiceScopeFactory scopeFactory,
    Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider homeConfig,
    ILoggerFactory loggerFactory,
    ISystemClock systemClock,
    IOptions<AutomationFreshnessOptions> freshnessOptions,
    IOptions<TelemetryIngestOptions> telemetryIngestOptions,
    Lazy<ICooldownGate> cooldownGateSource) : ITriggerPluginRegistration
{
    private readonly IUserLocationFeed _locationFeed = new DeferredUserLocationFeed(locationFeed);
    private readonly ICooldownGate _cooldownGate = new DeferredCooldownGate(cooldownGateSource);

    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => new ITriggerPluginFactory[]
    {
        new StateChangeTriggerPluginFactory(
            stateFeed,
            scopeFactory,
            systemClock,
            freshnessOptions.Value.StaleTtl,
            loggerFactory.CreateLogger<StateChangeTriggerPlugin>(),
            telemetryIngestOptions.Value.SourceTimeWindow),
        new DeviceEventTriggerPluginFactory(eventFeed, loggerFactory.CreateLogger<DeviceEventTriggerPlugin>()),
        new GeofenceEnterTriggerPluginFactory(_locationFeed, loggerFactory.CreateLogger<GeofenceTriggerPlugin>()),
        new GeofenceLeaveTriggerPluginFactory(_locationFeed, loggerFactory.CreateLogger<GeofenceTriggerPlugin>()),
        new CronTriggerPluginFactory(homeConfig, loggerFactory.CreateLogger<CronTriggerPlugin>()),
        new WebhookTriggerPluginFactory(webhookService),
        new SunTriggerPluginFactory(homeConfig, loggerFactory.CreateLogger<SunTriggerPlugin>()),

        new CameraObjectDetectedTriggerPluginFactory(
            eventFeed, _cooldownGate, loggerFactory.CreateLogger<CameraObjectDetectedTriggerPlugin>()),
        new CameraPlateRecognizedTriggerPluginFactory(
            eventFeed, loggerFactory.CreateLogger<CameraPlateRecognizedTriggerPlugin>()),
        new CameraSoundDetectedTriggerPluginFactory(
            eventFeed, _cooldownGate, loggerFactory.CreateLogger<CameraSoundDetectedTriggerPlugin>()),
        new CameraMotionTriggerPluginFactory(
            eventFeed, _cooldownGate, loggerFactory.CreateLogger<CameraMotionTriggerPlugin>()),
    };
}

internal sealed class DeferredUserLocationFeed(Lazy<IUserLocationFeed> feed) : IUserLocationFeed
{
    public void Subscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler) => feed.Value.Subscribe(handler);

    public void Unsubscribe(Func<UserLocationSnapshot, CancellationToken, Task> handler) => feed.Value.Unsubscribe(handler);

    public Task PublishAsync(UserLocationSnapshot snapshot, CancellationToken cancellationToken) =>
        feed.Value.PublishAsync(snapshot, cancellationToken);
}

internal sealed class DeferredCooldownGate(Lazy<ICooldownGate> gate) : ICooldownGate
{
    public Task<bool> TryClaimAsync(string key, TimeSpan window, CancellationToken cancellationToken) =>
        gate.Value.TryClaimAsync(key, window, cancellationToken);
}
