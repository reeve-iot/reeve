using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class GeofenceTriggerPlugin(
    IUserLocationFeed locationFeed,
    IReadOnlyDictionary<string, string> config,
    GeofenceEventType expectedEventType,
    ILogger<GeofenceTriggerPlugin> logger) : ITriggerPlugin
{
    private TriggerContext? _context;
    private Guid _geofenceId;
    private Guid _userId;
    private bool _isAuthorized = true;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;

        if (_context.OwnerId == Guid.Empty)
        {
            logger.LogWarning("Geofence trigger started with empty OwnerId. This trigger will not fire.");
            _isAuthorized = false;
        }

        if (config.TryGetValue("geofenceId", out var geofenceIdStr) && Guid.TryParse(geofenceIdStr, out var geofenceId))
        {
            _geofenceId = geofenceId;
        }

        if (config.TryGetValue("userId", out var userIdStr) && Guid.TryParse(userIdStr, out var userId))
        {
            if (userId != _context.OwnerId)
            {
                logger.LogWarning("Unauthorized userId {UserId} requested in geofence trigger configuration by owner {OwnerId}. This trigger will not fire.", userId, _context.OwnerId);
                _isAuthorized = false;
            }
            _userId = userId;
        }
        else
        {
            _userId = _context.OwnerId;
        }

        locationFeed.Subscribe(OnLocationChangedAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        locationFeed.Unsubscribe(OnLocationChangedAsync);
        return Task.CompletedTask;
    }

    private async Task OnLocationChangedAsync(UserLocationSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!_isAuthorized)
        {
            return;
        }

        if (snapshot.UserId != _userId)
        {
            return;
        }

        if (_geofenceId == Guid.Empty)
        {
            if (snapshot.GeofenceEvents.Any(e => e.EventType == expectedEventType))
            {
                await (_context?.FireAsync(FireDedupKey.ForLocation(snapshot, expectedEventType), null, cancellationToken) ?? Task.CompletedTask);
            }
            return;
        }

        if (snapshot.GeofenceEvents.Any(e => e.GeofenceId == _geofenceId && e.EventType == expectedEventType))
        {
            await (_context?.FireAsync(FireDedupKey.ForLocation(snapshot, expectedEventType), null, cancellationToken) ?? Task.CompletedTask);
        }
    }

    public ValueTask DisposeAsync()
    {
        locationFeed.Unsubscribe(OnLocationChangedAsync);
        return ValueTask.CompletedTask;
    }
}

public sealed class GeofenceEnterTriggerPluginFactory(
    IUserLocationFeed locationFeed,
    ILogger<GeofenceTriggerPlugin> logger) : ITriggerPluginFactory
{
    public string TriggerTypeId => "GeofenceEnter";
    public string DisplayName => "Geofence Enter Trigger";
    public string Description => "Triggers when a user enters a geofence.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("geofenceId", "Geofence ID", PluginConfigFieldType.Text, false, false, null, "Optional. The unique ID of the geofence. If empty, triggers for any geofence."),
        new PluginConfigField("userId", "User ID", PluginConfigFieldType.Text, false, false, null, "Optional. If empty, defaults to the automation owner's user ID. Must match the automation owner — other users' IDs are not permitted.")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        new GeofenceTriggerPlugin(locationFeed, config, GeofenceEventType.Enter, logger);
}

public sealed class GeofenceLeaveTriggerPluginFactory(
    IUserLocationFeed locationFeed,
    ILogger<GeofenceTriggerPlugin> logger) : ITriggerPluginFactory
{
    public string TriggerTypeId => "GeofenceLeave";
    public string DisplayName => "Geofence Leave Trigger";
    public string Description => "Triggers when a user leaves a geofence.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("geofenceId", "Geofence ID", PluginConfigFieldType.Text, false, false, null, "Optional. The unique ID of the geofence. If empty, triggers for any geofence."),
        new PluginConfigField("userId", "User ID", PluginConfigFieldType.Text, false, false, null, "Optional. If empty, defaults to the automation owner's user ID. Must match the automation owner — other users' IDs are not permitted.")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        new GeofenceTriggerPlugin(locationFeed, config, GeofenceEventType.Leave, logger);
}
