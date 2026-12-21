using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.PluginAbstractions.Devices;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cameras.Motion;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginAbstractions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Devices;

public sealed class DeviceService(
    ReeveDbContext dbContext,
    ISystemClock systemClock,
    IPluginInstanceManager pluginInstanceManager,
    IDeviceRealtimeNotifier realtimeNotifier,
    DomainMetrics domainMetrics,
    IAuditWriter auditWriter,
    IAuthorizationService authorizationService,
    ICurrentUserAccessor currentUserAccessor,
    DeviceAccessContextProvider accessContexts,
    ICameraPtzQuietWindow ptzQuietWindow,
    ILogger<DeviceService> logger,
    SessionLossReader sessionLoss,
    ReeveReadDbContext? readDbContext = null,
    Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Configuration.AutomationFreshnessOptions>? freshnessOptions = null) : IDeviceService, Reeve.PluginAbstractions.Devices.IDeviceService, IPrivilegedDeviceCommandDispatcher, ICommandAssignmentPreflight, ISourceTargetedCommandDispatcher
{
    private const string FailureOutcome = "failure";
    private const string UnknownPluginType = "unknown";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ReeveDbContext readDbContext = readDbContext ?? dbContext;
    private readonly ISystemClock systemClock = systemClock;
    private readonly IPluginInstanceManager pluginInstanceManager = pluginInstanceManager;
    private readonly IDeviceRealtimeNotifier realtimeNotifier = realtimeNotifier;
    private readonly DomainMetrics domainMetrics = domainMetrics;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IAuthorizationService authorizationService = authorizationService;
    private readonly ICurrentUserAccessor currentUserAccessor = currentUserAccessor;
    private readonly DeviceAccessContextProvider accessContexts = accessContexts;
    private readonly Reeve.Infrastructure.Configuration.AutomationFreshnessOptions freshness =
        freshnessOptions?.Value ?? new Reeve.Infrastructure.Configuration.AutomationFreshnessOptions();

    public async Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid userId, Guid deviceId, DeviceHistoryQuery query, CancellationToken cancellationToken = default)
    {
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var deviceExists = await dbContext.LogicalDevices.AsNoTracking().AnyAsync(entity => entity.Id == deviceId, cancellationToken);
        if (!deviceExists)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var now = systemClock.UtcNow;
        var access = ResolveAccess(accessContext, deviceId, now);
        if (!access.CanView)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        await EnsureVisibleWithinPatScopeAsync(deviceId, cancellationToken);

        var toUtc = query.ToUtc ?? now;
        var fromUtc = query.FromUtc ?? toUtc.AddHours(-24);
        var limit = Math.Clamp(query.Limit, 1, 1000);

        var telemetryQuery = readDbContext.TelemetrySamples
            .AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId);

        if (!string.IsNullOrWhiteSpace(query.MetricName))
        {
            telemetryQuery = WhereMetricName(telemetryQuery, query.MetricName.Trim());
        }

        var telemetry = await telemetryQuery
            .AsNoTracking()
            .Where(entity => entity.RecordedAtUtc >= fromUtc && entity.RecordedAtUtc <= toUtc)
            .OrderByDescending(entity => entity.RecordedAtUtc)
            .Take(limit)
            .OrderBy(entity => entity.RecordedAtUtc)
            .Select(entity => new DeviceTelemetrySampleResponse(
                entity.Id,
                entity.RecordedAtUtc,
                entity.MetricName,
                entity.NumericValue,
                entity.TextValue,
                entity.BoolValue,
                entity.Unit,
                entity.Quality))
            .ToListAsync(cancellationToken);

        var stateEvents = await readDbContext.DeviceStateEvents
            .AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId && entity.OccurredAtUtc >= fromUtc && entity.OccurredAtUtc <= toUtc)
            .OrderByDescending(entity => entity.OccurredAtUtc)
            .Take(limit)
            .OrderBy(entity => entity.OccurredAtUtc)
            .Select(entity => new DeviceStateEventResponse(
                entity.Id,
                entity.OccurredAtUtc,
                entity.StateProperty,
                entity.PreviousValue,
                entity.NewValue,
                entity.EventSource))
            .ToListAsync(cancellationToken);

        return new DeviceHistoryResponse(deviceId, fromUtc, toUtc, telemetry, stateEvents);
    }

    internal static IQueryable<TelemetrySample> WhereMetricName(IQueryable<TelemetrySample> samples, string metricName)
    {
        var lower = metricName.ToLowerInvariant();
        return lower == metricName
            ? samples.Where(entity => entity.MetricName == metricName)
            : samples.Where(entity => entity.MetricName == metricName || entity.MetricName == lower);
    }

    public async Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default, string? idempotencyKey = null)
    {
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var device = await dbContext.LogicalDevices
            .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Capabilities)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken);

        if (device is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var access = ResolveAccess(accessContext, deviceId, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(deviceId);
        }

        await EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);
        await EnsureNotRetiredAsync(device, accessContext, cancellationToken);

        return await SetRawPropertiesCoreAsync(userId, device, targetSource: null, properties, idempotencyKey, cancellationToken);
    }

    private async Task<DeviceCommandResponse> SetRawPropertiesCoreAsync(
        Guid userId,
        LogicalDevice device,
        DeviceSource? targetSource,
        IReadOnlyDictionary<string, JsonElement> properties,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var deviceId = device.Id;

        if (properties is null || properties.Count == 0)
        {
            throw new InvalidDeviceCommandException("At least one property is required.");
        }

        if (properties.Count > MaxCommandValueCount)
        {
            throw new InvalidDeviceCommandException(
                $"A raw-property write may set at most {MaxCommandValueCount} properties (received {properties.Count}).");
        }

        EnsureStorableRawProperties(properties);

        var controllableCapabilities = (targetSource is null
                ? device.Capabilities
                    .Where(entity => entity.IsControllable)
                    .Select(entity => entity.CapabilityKey)
                : targetSource.Capabilities
                    .Where(capability => capability.IsControllable)
                    .Select(capability => capability.CapabilityKey))
            .ToArray();
        var unmapped = (targetSource is null
            ? CanonicalDeviceStateReader.Read(device)
            : CanonicalDeviceStateReader.Read(targetSource))?.Device.UnmappedProperties;

        if (!RawPropertyKeys.AnyWritable(controllableCapabilities, unmapped))
        {
            throw new InvalidDeviceCommandException("The device does not expose controllable capabilities or writable unmapped properties.");
        }

        var invalidKeys = RawPropertyKeys.Unsupported(properties.Keys, controllableCapabilities, unmapped);

        if (invalidKeys.Count > 0)
        {
            throw new InvalidDeviceCommandException($"Unsupported property: {string.Join(", ", invalidKeys)}.");
        }

        var now = systemClock.UtcNow;
        var payloadJson = JsonSerializer.Serialize(properties, SerializerOptions);
        var commandName = properties.Count == 1 ? properties.Keys.Single() : "composite";

        var (logEntry, existing) = await ReserveCommandLogAsync(device.Id, userId, commandName, payloadJson, idempotencyKey, now, cancellationToken, targetSource?.Id);
        if (existing is not null)
        {
            return await ReplayCommandAsync(existing, () => Task.FromResult(RequireDispatchPlugin(ResolveRawSource(device, targetSource), typed: false, deviceId)));
        }

        await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(
            ActorUserId: userId,
            Action: "device.command.send",
            EntityType: "device",
            EntityId: deviceId,
            Metadata: new { commandName, raw = true, keys = properties.Keys.ToArray() }),
            cancellationToken);

        DeviceCommandResponse response;
        string? pluginTypeId = null;

        try
        {
            var source = ResolveRawSource(device, targetSource);
            pluginTypeId = pluginInstanceManager.GetPluginTypeId(source.PluginInstanceId);
            var inputPlugin = RequireDispatchPlugin(source, typed: false, deviceId);

            await inputPlugin.SendDeviceCommandAsync(source.ExternalId, commandName, payloadJson, cancellationToken);
            logEntry.Complete(CommandExecutionStatus.Accepted, systemClock.UtcNow, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, "success");
            response = CommandOutcome(logEntry);
        }
        catch (InvalidDeviceCommandException ex)
        {
            logEntry.Complete(CommandExecutionStatus.Failed, systemClock.UtcNow, ex.Message);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, FailureOutcome);
            throw;
        }
        catch (Exception ex) when (IsAdapterTimeout(ex, cancellationToken))
        {
            logEntry.Complete(CommandExecutionStatus.TimedOut, systemClock.UtcNow, DeviceCommandTimeoutException.Describe(device.Id, pluginTypeId));
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, "timeout");
            await NotifyCommandStatusAsync(device.Id, logEntry, cancellationToken);
            return CommandOutcome(logEntry, pluginTypeId, ex);
        }
        catch (Exception exception) when (!IsInfrastructureFault(exception))
        {
            LogCommandFailure(exception, device.Id, commandName, pluginTypeId);
            logEntry.Complete(CommandExecutionStatus.Failed, systemClock.UtcNow, exception.Message);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, FailureOutcome);
            response = CommandOutcome(logEntry);
        }

        await NotifyCommandStatusAsync(device.Id, logEntry, cancellationToken);

        return response;
    }

    private Task NotifyCommandStatusAsync(Guid deviceId, DeviceCommandLog logEntry, CancellationToken cancellationToken)
        => realtimeNotifier.NotifyDeviceCommandStatusChangedAsync(
            new DeviceCommandStatusChangedEvent(
                deviceId,
                logEntry.Id,
                logEntry.CommandName,
                logEntry.Status.ToString(),
                logEntry.FailureReason,
                logEntry.CreatedAtUtc,
                logEntry.CompletedAtUtc),
            cancellationToken);

    public async Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default, string? idempotencyKey = null)
    {
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var device = await LoadDeviceForCommandAsync(deviceId, cancellationToken);

        var access = ResolveAccess(accessContext, deviceId, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(deviceId);
        }

        await EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);
        await EnsureNotRetiredAsync(device, accessContext, cancellationToken);

        return await DispatchValidatedCanonicalCommandAsync(userId, device, targetSource: null, request, idempotencyKey, cancellationToken);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandBypassingAccessAsync(Guid actorUserId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default)
    {
        var device = await LoadDeviceForCommandAsync(deviceId, cancellationToken);
        await EnsureNotRetiredAsync(device, null, cancellationToken);
        return await DispatchValidatedCanonicalCommandAsync(actorUserId, device, targetSource: null, request, idempotencyKey: null, cancellationToken);
    }

    private async Task<LogicalDevice> LoadDeviceForCommandAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await dbContext.LogicalDevices
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken);
        return device ?? throw new DeviceNotFoundException(deviceId);
    }

    private async Task EnsureNotRetiredAsync(LogicalDevice device, UserAccessContext? accessContext, CancellationToken cancellationToken)
    {
        if (!device.IsRetired) return;
        if (accessContext is null) throw new InvalidDeviceCommandException("This device is retired.");
        var replacements = await ReadReplacementsAsync([device], accessContext, systemClock.UtcNow, cancellationToken);
        var reason = replacements.TryGetVisible(device, out _, out var name) ? $"replaced by {name}"
            : replacements.IsRemoved(device) ? "the replacement was removed"
            : "replaced by another device";
        throw new InvalidDeviceCommandException($"This device is retired; {reason}.");
    }

    private async Task<LogicalDevice> LoadDeviceForSourceCommandAsync(Guid deviceSourceId, CancellationToken cancellationToken)
    {
        var device = await dbContext.LogicalDevices
            .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Capabilities)
            .SingleOrDefaultAsync(entity => entity.Sources.Any(s => s.Id == deviceSourceId), cancellationToken);
        return device ?? throw new DeviceNotFoundException(deviceSourceId);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandToSourceAsync(Guid userId, Guid deviceSourceId, CanonicalDeviceCommandRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var device = await LoadDeviceForSourceCommandAsync(deviceSourceId, cancellationToken);
        var target = device.Sources.First(s => s.Id == deviceSourceId);

        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var access = ResolveAccess(accessContext, device.Id, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(device.Id);
        }

        await EnsureDeviceWithinPatScopeAsync(device.Id, cancellationToken);

        return await DispatchValidatedCanonicalCommandAsync(userId, device, target, request, idempotencyKey, cancellationToken);
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandFromValuesToSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> values, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        if (values is null || values.Count == 0)
        {
            throw new InvalidDeviceCommandException("At least one capability value is required.");
        }

        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var device = await LoadDeviceForSourceCommandAsync(deviceSourceId, cancellationToken);

        var access = ResolveAccess(accessContext, device.Id, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(device.Id);
        }

        await EnsureDeviceWithinPatScopeAsync(device.Id, cancellationToken);

        var target = device.Sources.First(s => s.Id == deviceSourceId);
        if (!Enum.TryParse<Reeve.Contracts.Devices.Canonical.DeviceType>(target.DeviceType, ignoreCase: true, out var deviceType)
            || !CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var catalog))
        {
            throw new InvalidDeviceCommandException(
                $"Device type '{target.DeviceType}' has no canonical capability catalog.");
        }

        var catalogByKey = catalog.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        var commandValues = new List<DeviceCommandValue>(values.Count);
        foreach (var (key, rawValue) in values)
        {
            commandValues.Add(BuildInferredCommandValue(key, rawValue, catalogByKey));
        }

        return await SendCanonicalCommandToSourceAsync(userId, deviceSourceId, new CanonicalDeviceCommandRequest(deviceType, commandValues), idempotencyKey, cancellationToken);
    }

    public async Task<DeviceCommandResponse> SetRawPropertiesOnSourceAsync(Guid userId, Guid deviceSourceId, IReadOnlyDictionary<string, JsonElement> properties, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var device = await LoadDeviceForSourceCommandAsync(deviceSourceId, cancellationToken);
        var target = device.Sources.First(s => s.Id == deviceSourceId);

        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var access = ResolveAccess(accessContext, device.Id, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(device.Id);
        }

        await EnsureDeviceWithinPatScopeAsync(device.Id, cancellationToken);

        return await SetRawPropertiesCoreAsync(userId, device, target, properties, idempotencyKey, cancellationToken);
    }

    private sealed record CommandContext(
        Reeve.Contracts.Devices.Canonical.DeviceType DeviceType,
        IReadOnlyList<CanonicalCapabilityDescriptor> Catalog,
        DeviceSource Source,
        CommandTargets Targets,
        CapabilityAvailabilityDescriptor? Descriptor);

    private static CommandContext ResolveCommandContext(
        LogicalDevice device, DeviceSource? targetSource, Reeve.Contracts.Devices.Canonical.DeviceType requestedType)
    {
        if (!Enum.TryParse<Reeve.Contracts.Devices.Canonical.DeviceType>(device.DeviceType, true, out var deviceType)
            || !CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var catalog))
        {
            throw new InvalidDeviceCommandException($"Device type '{device.DeviceType}' has no canonical capability catalog.");
        }

        if (requestedType != deviceType)
        {
            throw new InvalidDeviceCommandException(
                $"Request DeviceType '{requestedType}' does not match the device's actual type '{deviceType}'.");
        }

        var source = targetSource;
        if (source is null)
        {
            var activeSourceId = device.ActiveSourceId
                ?? throw new DeviceOfflineCommandException();
            source = device.Sources.First(s => s.Id == activeSourceId);
        }

        var commandedDescriptor = DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson);
        var targets = new CommandTargets(commandedDescriptor, device.Sources
            .Where(other => other.Id != source.Id)
            .Select(other => DeviceProjection.DeserializeAvailabilityDescriptor(other.CurrentState?.CapabilityDescriptorJson))
            .ToArray());
        return new CommandContext(deviceType, catalog, source, targets, commandedDescriptor);
    }

    public async Task<IReadOnlyList<RefusedCommandAssignment>> FindRefusedAssignmentsAsync(
        Guid? actorUserId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default)
    {
        var device = await LoadDeviceForCommandAsync(deviceId, cancellationToken);
        if (actorUserId is { } userId)
        {
            var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
            if (!ResolveAccess(accessContext, deviceId, systemClock.UtcNow).CanControl)
            {
                throw new DeviceAccessDeniedException(deviceId);
            }

            await EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);
        }

        if (request.Values is null || request.Values.Count == 0)
        {
            return [];
        }

        CommandContext context;
        try
        {
            context = ResolveCommandContext(device, targetSource: null, request.DeviceType);
        }
        catch (InvalidDeviceCommandException)
        {
            return [];
        }

        var refused = new List<RefusedCommandAssignment>();
        for (var index = 0; index < request.Values.Count; index++)
        {
            var value = request.Values[index];
            if (context.Descriptor is null)
            {
                var catalogEntry = context.Catalog.FirstOrDefault(entry => entry.Key == value?.Key);
                refused.Add(new RefusedCommandAssignment(
                    index, "The device has not declared any controllable canonical capabilities.", context.Targets.Code(value, catalogEntry)));
                continue;
            }

            try
            {
                BuildValidatedCanonicalCommand(context.DeviceType, [value], context.Descriptor, context.Catalog, context.Targets);
            }
            catch (InvalidDeviceCommandException exception)
            {
                refused.Add(new RefusedCommandAssignment(index, exception.Message, exception.Code));
            }
        }

        return refused;
    }

    private async Task<DeviceCommandResponse> DispatchValidatedCanonicalCommandAsync(Guid userId, LogicalDevice device, DeviceSource? targetSource, CanonicalDeviceCommandRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var deviceId = device.Id;

        if (request.Values is null || request.Values.Count == 0)
        {
            throw new InvalidDeviceCommandException("Canonical command requires at least one capability value.");
        }

        var resolution = ResolveCommandContext(device, targetSource, request.DeviceType);
        var deviceType = resolution.DeviceType;
        var catalog = resolution.Catalog;
        var source = resolution.Source;
        var targets = resolution.Targets;
        var descriptor = resolution.Descriptor
            ?? throw new InvalidDeviceCommandException(
                "The device has not declared any controllable canonical capabilities.",
                NoDescriptorCode(targets, catalog, request.Values));

        var deviceCommand = BuildValidatedCanonicalCommand(deviceType, request.Values, descriptor, catalog, targets);

        var now = systemClock.UtcNow;
        var commandName = deviceCommand.Values.Count == 1 ? deviceCommand.Values[0].Key : "composite";
        var payloadJson = JsonSerializer.Serialize(deviceCommand.Values, SerializerOptions);

        var (logEntry, existing) = await ReserveCommandLogAsync(device.Id, userId, commandName, payloadJson, idempotencyKey, now, cancellationToken, targetSource?.Id);
        if (existing is not null)
        {
            return await ReplayCommandAsync(existing, () => Task.FromResult(RequireDispatchPlugin(source, typed: true, deviceId)));
        }

        await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(
            ActorUserId: userId,
            Action: "device.command.send",
            EntityType: "device",
            EntityId: deviceId,
            Metadata: new { commandName, canonical = true, deviceType = deviceType.ToString(), keys = deviceCommand.Values.Select(v => v.Key).ToArray() }),
            cancellationToken);

        DeviceCommandResponse response;
        string? pluginTypeId = null;

        try
        {
            pluginTypeId = pluginInstanceManager.GetPluginTypeId(source.PluginInstanceId);
            var inputPlugin = RequireDispatchPlugin(source, typed: true, deviceId);

            if (deviceType == Reeve.Contracts.Devices.Canonical.DeviceType.Camera && deviceCommand.Values.Any(v => PtzCommandKeys.Contains(v.Key)))
            {
                await SignalPtzWindowAsync(device.Id, cancellationToken);
            }

            await inputPlugin.SendDeviceCommandAsync(source.ExternalId, deviceCommand, cancellationToken);
            logEntry.Complete(CommandExecutionStatus.Accepted, systemClock.UtcNow, null);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, "success");
            response = CommandOutcome(logEntry);
        }
        catch (InvalidDeviceCommandException ex)
        {
            logEntry.Complete(CommandExecutionStatus.Failed, systemClock.UtcNow, ex.Message);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, FailureOutcome);
            throw;
        }
        catch (TypedCommandsNotSupportedException ex)
        {
            logEntry.Complete(CommandExecutionStatus.Failed, systemClock.UtcNow, ex.Message);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, FailureOutcome);
            throw;
        }
        catch (Exception ex) when (IsAdapterTimeout(ex, cancellationToken))
        {
            logEntry.Complete(CommandExecutionStatus.TimedOut, systemClock.UtcNow, DeviceCommandTimeoutException.Describe(deviceId, pluginTypeId));
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, "timeout");
            await NotifyCommandStatusAsync(device.Id, logEntry, cancellationToken);
            return CommandOutcome(logEntry, pluginTypeId, ex);
        }
        catch (Exception exception) when (!IsInfrastructureFault(exception))
        {
            LogCommandFailure(exception, device.Id, commandName, pluginTypeId);
            logEntry.Complete(CommandExecutionStatus.Failed, systemClock.UtcNow, exception.Message);
            await dbContext.SaveChangesAsync(cancellationToken);
            domainMetrics.RecordDeviceCommand(pluginTypeId ?? UnknownPluginType, FailureOutcome);
            response = CommandOutcome(logEntry);
        }

        await NotifyCommandStatusAsync(device.Id, logEntry, cancellationToken);

        return response;
    }

    public async Task<DeviceCommandResponse> SendCanonicalCommandFromValuesAsync(
        Guid userId,
        Guid deviceId,
        IReadOnlyDictionary<string, JsonElement> values,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null)
    {
        if (values is null || values.Count == 0)
        {
            throw new InvalidDeviceCommandException("At least one capability value is required.");
        }

        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var deviceTypeName = await dbContext.LogicalDevices
            .Where(entity => entity.Id == deviceId)
            .Select(entity => entity.DeviceType)
            .SingleOrDefaultAsync(cancellationToken);
        if (deviceTypeName is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var access = ResolveAccess(accessContext, deviceId, systemClock.UtcNow);
        if (!access.CanControl)
        {
            throw new DeviceAccessDeniedException(deviceId);
        }

        await EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);

        if (!Enum.TryParse<Reeve.Contracts.Devices.Canonical.DeviceType>(deviceTypeName, ignoreCase: true, out var deviceType)
            || !CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var catalog))
        {
            throw new InvalidDeviceCommandException(
                $"Device type '{deviceTypeName}' has no canonical capability catalog; a widget can only command canonical capabilities.");
        }

        var catalogByKey = catalog.ToDictionary(entry => entry.Key, StringComparer.Ordinal);

        var commandValues = new List<DeviceCommandValue>(values.Count);
        foreach (var (key, rawValue) in values)
        {
            commandValues.Add(BuildInferredCommandValue(key, rawValue, catalogByKey));
        }

        var request = new CanonicalDeviceCommandRequest(deviceType, commandValues);

        return await SendCanonicalCommandAsync(userId, deviceId, request, cancellationToken, idempotencyKey);
    }

    private static DeviceCommandValue BuildInferredCommandValue(
        string key,
        JsonElement value,
        IReadOnlyDictionary<string, CanonicalCapabilityDescriptor> catalogByKey)
    {
        if (CanonicalPropertyKey.TryParseMember(key, out _, out _, out var channelMember))
        {
            return BuildCommandValueForKind(key, channelMember.Kind, value);
        }

        if (CanonicalPropertyKey.TryParse(key, out _, out _, out _))
        {
            return BuildCommandValueForKind(key, CapabilityKind.Toggle, value);
        }

        if (!catalogByKey.TryGetValue(key, out var catalogEntry))
        {
            throw new InvalidDeviceCommandException(
                $"'{key}' is not a canonical capability of this device. Widgets may only command canonical capabilities.");
        }

        return BuildCommandValueForKind(key, catalogEntry.Kind, value);
    }

    private static DeviceCommandValue BuildCommandValueForKind(string key, CapabilityKind kind, JsonElement value)
    {
        switch (kind)
        {
            case CapabilityKind.Toggle:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidDeviceCommandException($"Capability '{key}' requires a boolean value.");
                }

                return DeviceCommandValue.Toggle(key, value.GetBoolean());

            case CapabilityKind.Number:
                if (!TryReadDouble(value, out var number))
                {
                    throw new InvalidDeviceCommandException($"Capability '{key}' requires a numeric value.");
                }

                return DeviceCommandValue.Number(key, number);

            case CapabilityKind.Enum:
                return DeviceCommandValue.Enum(key, RequireString(value, key));

            case CapabilityKind.Text:
                return DeviceCommandValue.Text(key, RequireString(value, key));

            case CapabilityKind.OpenEnum:
                return DeviceCommandValue.OpenEnum(key, RequireString(value, key));

            case CapabilityKind.TokenSet:
                return DeviceCommandValue.TokenSet(key, RequireStringArray(value, key));

            case CapabilityKind.Color:
                return DeviceCommandValue.Color(key, ReadColor(value, key));

            case CapabilityKind.Channel:
                throw new InvalidDeviceCommandException(
                    $"Capability '{key}' is a channel list; command a specific channel member '{key}[<index>].isOn' instead.");

            default:
                throw new InvalidDeviceCommandException($"Capability '{key}' has an unsupported value kind '{kind}'.");
        }
    }

    private static bool TryReadDouble(JsonElement value, out double number)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetDouble(out number):
                return true;
            case JsonValueKind.String when double.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out number):
                return true;
            default:
                number = 0;
                return false;
        }
    }

    private static string RequireString(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
        {
            throw new InvalidDeviceCommandException($"Capability '{key}' requires a string value.");
        }

        return text;
    }

    private static List<string> RequireStringArray(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDeviceCommandException($"Capability '{key}' requires an array of strings.");
        }

        var tokens = new List<string>();
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } token)
            {
                throw new InvalidDeviceCommandException($"Capability '{key}' requires an array of strings.");
            }

            tokens.Add(token);
        }

        return tokens;
    }

    private static ColorValue ReadColor(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDeviceCommandException($"Capability '{key}' requires a color object value.");
        }

        try
        {
            return value.Deserialize<ColorValue>(SerializerOptions)
                ?? throw new InvalidDeviceCommandException($"Capability '{key}' requires a color object value.");
        }
        catch (JsonException)
        {
            throw new InvalidDeviceCommandException($"Capability '{key}' requires a valid color object value.");
        }
    }

    internal static DeviceCommand BuildValidatedCanonicalCommand(
        Reeve.Contracts.Devices.Canonical.DeviceType deviceType,
        IReadOnlyList<DeviceCommandValue> values,
        CapabilityAvailabilityDescriptor descriptor,
        IReadOnlyList<CanonicalCapabilityDescriptor> catalog,
        CommandTargets targets)
    {
        if (values.Count > MaxCommandValueCount)
        {
            throw new InvalidDeviceCommandException(
                $"A command may set at most {MaxCommandValueCount} capability values (received {values.Count}).");
        }

        var controllableByKey = descriptor.Capabilities
            .Where(capability => capability.Controllable)
            .ToDictionary(capability => capability.Key, StringComparer.Ordinal);
        var catalogByKey = catalog.ToDictionary(entry => entry.Key, StringComparer.Ordinal);

        foreach (var value in values)
        {
            if (ChannelMemberKeys.TryParse(value.Key, out var channelRoot, out var channelIndex, out var channelMember))
            {
                ValidateChannelValue(value, channelRoot, channelIndex, channelMember, controllableByKey, targets);
                continue;
            }

            if (!controllableByKey.TryGetValue(value.Key, out var instanceCapability))
            {
                catalogByKey.TryGetValue(value.Key, out var catalogForCode);
                throw new InvalidDeviceCommandException(
                    $"Capability '{value.Key}' is not a controllable capability of this device.", targets.Code(value, catalogForCode));
            }

            if (!catalogByKey.TryGetValue(value.Key, out var catalogEntry))
            {
                throw new InvalidDeviceCommandException($"Capability '{value.Key}' is not defined in the canonical catalog for '{deviceType}'.");
            }

            ValidateWaterHeaterBoostPair(value, values, targets, catalogEntry);

            if (value.Kind != catalogEntry.Kind)
            {
                throw new InvalidDeviceCommandException($"Capability '{value.Key}' expects a {catalogEntry.Kind} value but received {value.Kind}.");
            }

            ValidateKindSpecificValue(value, catalogEntry, instanceCapability, targets);
        }

        return new DeviceCommand(deviceType, values);
    }

    private static void ValidateWaterHeaterBoostPair(
        DeviceCommandValue value,
        IReadOnlyList<DeviceCommandValue> values,
        CommandTargets targets,
        CanonicalCapabilityDescriptor catalogEntry)
    {
        if (value.Key == WaterHeaterBoostKey && value.BoolValue == true
            && values.All(other => other.Key != WaterHeaterBoostDurationKey))
        {
            throw new InvalidDeviceCommandException(
                $"Capability '{WaterHeaterBoostKey}' cannot be turned on without '{WaterHeaterBoostDurationKey}' in the same command, so a boost always has a length.",
                targets.Code(value, catalogEntry));
        }

        if (value.Key == WaterHeaterBoostDurationKey
            && !values.Any(other => other.Key == WaterHeaterBoostKey && other.BoolValue == true))
        {
            throw new InvalidDeviceCommandException(
                $"Capability '{WaterHeaterBoostDurationKey}' is only accepted together with '{WaterHeaterBoostKey}' turned on in the same command.",
                targets.Code(value, catalogEntry));
        }
    }

    private static void ValidateKindSpecificValue(
        DeviceCommandValue value,
        CanonicalCapabilityDescriptor catalogEntry,
        CapabilityAvailability instanceCapability,
        CommandTargets targets)
    {
        switch (catalogEntry.Kind)
        {
            case CapabilityKind.Enum:
                ValidateEnumValue(value, catalogEntry, instanceCapability, targets);
                break;

            case CapabilityKind.Number:
                ValidateNumberValue(value, catalogEntry, instanceCapability, targets);
                break;

            case CapabilityKind.Toggle:
                if (value.BoolValue is null)
                {
                    throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a boolean value.");
                }

                break;

            case CapabilityKind.Text:
                if (value.TextValue is null)
                {
                    throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a text value.");
                }

                EnsureStorableCommandText(value.Key, value.TextValue);
                break;

            case CapabilityKind.OpenEnum:
                if (value.TextValue is null)
                {
                    throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a text value (OpenEnum).");
                }

                EnsureStorableCommandText(value.Key, value.TextValue);
                break;

            case CapabilityKind.TokenSet:
                ValidateTokenSetValue(value, catalogEntry, instanceCapability, targets);
                break;

            case CapabilityKind.Color:
                if (value.ColorValue is null)
                {
                    throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a color value.");
                }

                break;

            default:
                throw new InvalidDeviceCommandException($"Capability '{value.Key}' of kind {catalogEntry.Kind} cannot be commanded via the canonical command path.");
        }
    }

    private static void ValidateEnumValue(
        DeviceCommandValue value,
        CanonicalCapabilityDescriptor catalogEntry,
        CapabilityAvailability instanceCapability,
        CommandTargets targets)
    {
        if (value.TokenValue is null)
        {
            throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires an enum token value.");
        }

        if (CommandValueDomain.EnumTokenViolation(value.Key, value.TokenValue, catalogEntry, instanceCapability) is { } tokenViolation)
        {
            throw new InvalidDeviceCommandException(tokenViolation, targets.Code(value, catalogEntry));
        }
    }

    private static void ValidateNumberValue(
        DeviceCommandValue value,
        CanonicalCapabilityDescriptor catalogEntry,
        CapabilityAvailability instanceCapability,
        CommandTargets targets)
    {
        if (value.NumberValue is not double number)
        {
            throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a numeric value.");
        }

        if (!double.IsFinite(number))
        {
            throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a finite numeric value.");
        }

        if (CommandValueDomain.NumberViolation(value.Key, number, catalogEntry, instanceCapability) is { } numberViolation)
        {
            throw new InvalidDeviceCommandException(numberViolation, targets.Code(value, catalogEntry));
        }
    }

    private static void ValidateTokenSetValue(
        DeviceCommandValue value,
        CanonicalCapabilityDescriptor catalogEntry,
        CapabilityAvailability instanceCapability,
        CommandTargets targets)
    {
        if (value.TokensValue is null)
        {
            throw new InvalidDeviceCommandException($"Capability '{value.Key}' requires a token set.");
        }

        if (value.TokensValue.Count > MaxTokenSetCount)
        {
            throw new InvalidDeviceCommandException(
                $"Capability '{value.Key}' accepts at most {MaxTokenSetCount} tokens (received {value.TokensValue.Count}).");
        }

        foreach (var token in value.TokensValue)
        {
            if (token is null)
            {
                throw new InvalidDeviceCommandException($"Capability '{value.Key}' must not contain a null token.");
            }

            EnsureStorableCommandText(value.Key, token);

            if (CommandValueDomain.TokenSetMemberViolation(value.Key, token, instanceCapability) is { } memberViolation)
            {
                throw new InvalidDeviceCommandException(memberViolation, targets.Code(value, catalogEntry));
            }
        }
    }

    private const string WaterHeaterBoostKey = "waterheater.boost";

    private const string WaterHeaterBoostDurationKey = "waterheater.boostDuration";

    private const int MaxCommandValueCount = 64;

    private const int MaxCommandTextLength = 1024;

    private const int MaxTokenSetCount = 64;

    private const int MaxRawPropertyStringLength = 65536;

    private static void EnsureStorableCommandText(string key, string text)
    {
        if (text.Length > MaxCommandTextLength)
        {
            throw new InvalidDeviceCommandException(
                $"Text value for capability '{key}' exceeds the maximum length of {MaxCommandTextLength} characters.");
        }

        foreach (var character in text)
        {
            if (char.IsControl(character))
            {
                throw new InvalidDeviceCommandException(
                    $"Text value for capability '{key}' must not contain control characters.");
            }
        }
    }

    private static void EnsureStorableRawProperties(IReadOnlyDictionary<string, JsonElement> properties)
    {
        foreach (var (key, element) in properties)
        {
            if (ContainsNul(key))
            {
                throw new InvalidDeviceCommandException("Raw-property keys must not contain NUL characters.");
            }

            if (JsonContainsNul(element))
            {
                throw new InvalidDeviceCommandException(
                    $"Raw-property '{key}' contains a NUL character that cannot be stored.");
            }

            if (JsonMaxStringLength(element) > MaxRawPropertyStringLength)
            {
                throw new InvalidDeviceCommandException(
                    $"Raw-property '{key}' contains a string value exceeding the maximum length of {MaxRawPropertyStringLength} characters.");
            }
        }
    }

    private static int JsonMaxStringLength(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString()?.Length ?? 0;
            case JsonValueKind.Object:
                var maxObj = 0;
                foreach (var property in element.EnumerateObject())
                {
                    maxObj = Math.Max(maxObj, Math.Max(property.Name.Length, JsonMaxStringLength(property.Value)));
                }

                return maxObj;
            case JsonValueKind.Array:
                var maxArr = 0;
                foreach (var item in element.EnumerateArray())
                {
                    maxArr = Math.Max(maxArr, JsonMaxStringLength(item));
                }

                return maxArr;
            default:
                return 0;
        }
    }

    private static bool JsonContainsNul(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return ContainsNul(element.GetString());
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (ContainsNul(property.Name) || JsonContainsNul(property.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (JsonContainsNul(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static bool ContainsNul(string? value) => value is not null && value.Contains('\0');

    private static void ValidateChannelValue(
        DeviceCommandValue value,
        string channelRoot,
        int channelIndex,
        string channelMember,
        IReadOnlyDictionary<string, CapabilityAvailability> controllableByKey,
        CommandTargets targets)
    {
        var channelListKey = ChannelMemberKeys.ListKey(channelRoot);
        if (!controllableByKey.TryGetValue(channelListKey, out var channelCapability)
            || channelCapability.Kind != CapabilityKind.Channel
            || !CanonicalPropertyKey.TryParseMember(value.Key, out _, out _, out var memberEntry))
        {
            throw new InvalidDeviceCommandException(
                $"Capability '{channelListKey}' is not a controllable channel capability of this device.", targets.ChannelCode(value.Key));
        }

        if (value.Kind != memberEntry.Kind)
        {
            throw new InvalidDeviceCommandException(
                $"Channel '{value.Key}' expects a {memberEntry.Kind} value but received {value.Kind}.");
        }

        if (memberEntry.Kind == CapabilityKind.Toggle && value.BoolValue is null)
        {
            throw new InvalidDeviceCommandException($"Channel '{value.Key}' requires a boolean value.");
        }

        if (DeclaredChannelNumbersHelper.GetDeclaredNumbers(channelCapability)?.Contains(channelIndex) != true)
        {
            throw new InvalidDeviceCommandException(
                $"Channel index {channelIndex} is out of range for capability '{channelListKey}' of this device.", targets.ChannelCode(value.Key));
        }

        if (!ChannelMemberDeclarations.IsDeclared(channelCapability, channelIndex, channelMember))
        {
            throw new InvalidDeviceCommandException(
                $"Channel {channelIndex} of capability '{channelListKey}' declares no '{channelMember}' member on this device.", targets.ChannelCode(value.Key));
        }

        if (!ChannelMemberDeclarations.IsControllable(channelCapability, channelIndex, channelMember))
        {
            throw new InvalidDeviceCommandException($"Channel '{value.Key}' is not controllable on this device.", targets.ChannelCode(value.Key));
        }

        var instance = ChannelMemberDeclarations.Instance(channelCapability, channelIndex, channelMember, value.Key, memberEntry);
        ValidateKindSpecificValue(value, memberEntry, instance, targets);
    }

    private static string? NoDescriptorCode(CommandTargets targets, IReadOnlyList<CanonicalCapabilityDescriptor> catalog, IReadOnlyList<DeviceCommandValue> values)
    {
        if (values[0] is null) return null;

        var first = values[0];
        return targets.Code(first, catalog.FirstOrDefault(entry => entry.Key == first?.Key));
    }

    internal sealed record CommandTargets(
        CapabilityAvailabilityDescriptor? Commanded, IReadOnlyList<CapabilityAvailabilityDescriptor?> Others)
    {
        public string? Code(DeviceCommandValue? value, CanonicalCapabilityDescriptor? catalogEntry) =>
            value?.Key is null
                ? null
                : DeviceCommandTargetCodes.Decide(Commanded, Others, value.Key, instance => CommandValueDomain.Fits(value, catalogEntry, instance));

        public string? ChannelCode(string key) => DeviceCommandTargetCodes.Decide(Commanded, Others, key);
    }

    private Task<UserAccessContext> BuildAccessContextAsync(Guid userId, CancellationToken cancellationToken)
        => accessContexts.GetAsync(userId, cancellationToken);

    private Task EnsureDeviceWithinPatScopeAsync(Guid deviceId, CancellationToken cancellationToken)
        => accessContexts.EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);

    private async Task EnsureVisibleWithinPatScopeAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        if (!(await accessContexts.FilterWithinPatScopeAsync([deviceId], cancellationToken)).Contains(deviceId))
        {
            throw new DeviceNotFoundException(deviceId);
        }
    }

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetTypedDevicesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        IQueryable<LogicalDevice> query = readDbContext.LogicalDevices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Room)
            .Include(entity => entity.Capabilities)
            .Include(entity => entity.ChannelLabels);

        if (!accessContext.BaseCanView)
        {
            var deviceIdsWithOverrides = accessContext.Overrides.Keys.ToArray();
            query = query.Where(d => deviceIdsWithOverrides.Contains(d.Id));
        }

        var devices = await query
            .OrderBy(entity => entity.FriendlyName)
            .ToListAsync(cancellationToken);

        var pluginsById = await LoadPluginAttributionAsync(cancellationToken);
        var subjectsByDevice = await LoadLocationSubjectsAsync(cancellationToken);

        var principal = currentUserAccessor.Principal;
        var scopeAllowed = principal is null
            ? null
            : await authorizationService.FilterDevicesWithinPatScopeAsync(
                principal, devices.Select(d => d.Id).ToArray(), cancellationToken);

        var visibleDevices = devices
            .Where(device => scopeAllowed is null || scopeAllowed.Contains(device.Id))
            .Select(device => {
                var access = ResolveAccess(accessContext, device.Id, now);
                return new { Device = device, Access = access };
            })
            .Where(item => item.Access.CanView)
            .ToArray();
        var replacements = await ReadReplacementsAsync(visibleDevices.Select(item => item.Device), accessContext, now, cancellationToken);
        var lastEvents = await LoadLastEventsAsync(visibleDevices.Select(item => item.Device), now, cancellationToken);
        var lostInstances = await ReadLostInstancesAsync(visibleDevices.Select(item => item.Device), cancellationToken);
        return visibleDevices.Select(item => WithReplacement(
            MapTypedSummary(item.Device, item.Access, now, freshness, pluginsById, subjectsByDevice, lastEvents, lostInstances), item.Device, replacements)).ToArray();
    }

    private async Task<IReadOnlyDictionary<Guid, DeviceLastEventResponse>> LoadLastEventsAsync(
        IEnumerable<LogicalDevice> devices, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = devices
            .Where(device => device.DeviceType.Equals("SceneController", StringComparison.OrdinalIgnoreCase))
            .Select(device => device.Id)
            .ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, DeviceLastEventResponse>();
        var since = now.AddDays(-90);
        var latest = await readDbContext.DeviceEventLogs
            .AsNoTracking()
            .Where(entry => ids.Contains(entry.LogicalDeviceId) && entry.OccurredAtUtc >= since)
            .GroupBy(entry => entry.LogicalDeviceId)
            .Select(group => group.OrderByDescending(entry => entry.OccurredAtUtc)
                .Select(entry => new { entry.LogicalDeviceId, entry.OccurredAtUtc, entry.ButtonIndex })
                .First())
            .ToListAsync(cancellationToken);
        return latest.ToDictionary(row => row.LogicalDeviceId, row => new DeviceLastEventResponse(row.OccurredAtUtc, row.ButtonIndex));
    }

    public async Task<TypedDeviceDetailResponse> GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);
        var device = await dbContext.LogicalDevices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Room)
            .Include(entity => entity.Capabilities)
            .Include(entity => entity.ChannelLabels)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken);

        if (device is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var commandLogQuery = dbContext.DeviceCommandLogs
            .AsNoTracking()
            .Where(e => e.LogicalDeviceId == device.Id);

        var commandLogEntries = await commandLogQuery
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(20)
            .ToListAsync(cancellationToken);

        var access = ResolveAccess(accessContext, deviceId, now);
        if (!access.CanView)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        await EnsureVisibleWithinPatScopeAsync(deviceId, cancellationToken);

        var pluginsById = await LoadPluginAttributionAsync(cancellationToken);
        var subjectsByDevice = await LoadLocationSubjectsAsync(cancellationToken);
        var replacements = await ReadReplacementsAsync([device], accessContext, now, cancellationToken);
        var lostInstances = await ReadLostInstancesAsync([device], cancellationToken);
        return WithReplacement(MapTypedDetail(device, commandLogEntries, access, now, freshness, pluginsById, subjectsByDevice, lostInstances), device, replacements);
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;
        var accessContext = await BuildAccessContextAsync(userId, cancellationToken);

        var principal = currentUserAccessor.Principal;
        var scopeAllowed = principal is null
            ? null
            : await authorizationService.FilterDevicesWithinPatScopeAsync(principal, deviceIds, cancellationToken);

        var devices = await dbContext.LogicalDevices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Room)
            .Include(entity => entity.Capabilities)
            .Include(entity => entity.ChannelLabels)
            .Where(d => deviceIds.Contains(d.Id))
            .ToListAsync(cancellationToken);

        var pluginsById = await LoadPluginAttributionAsync(cancellationToken);
        var subjectsByDevice = await LoadLocationSubjectsAsync(cancellationToken);

        var visibleDevices = devices
            .Select(device => new { Device = device, Access = ResolveAccess(accessContext, device.Id, now) })
            .Where(item => item.Access.CanView && (scopeAllowed is null || scopeAllowed.Contains(item.Device.Id)))
            .ToArray();
        var logsByDevice = await ReadRecentCommandLogsAsync(visibleDevices.Select(item => item.Device.Id).ToArray(), cancellationToken);
        var replacements = await ReadReplacementsAsync(visibleDevices.Select(item => item.Device), accessContext, now, cancellationToken);
        var lostInstances = await ReadLostInstancesAsync(visibleDevices.Select(item => item.Device), cancellationToken);
        return visibleDevices.Select(item =>
        {
            var logs = logsByDevice.TryGetValue(item.Device.Id, out var deviceLogs) ? deviceLogs : [];
            return WithReplacement(MapTypedDetail(item.Device, logs, item.Access, now, freshness, pluginsById, subjectsByDevice, lostInstances), item.Device, replacements);
        }).ToArray();
    }

    private async Task<Dictionary<Guid, List<DeviceCommandLog>>> ReadRecentCommandLogsAsync(Guid[] deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Length == 0)
        {
            return [];
        }

        var rows = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(device => deviceIds.Contains(device.Id))
            .SelectMany(device => dbContext.DeviceCommandLogs
                .Where(e => e.LogicalDeviceId == device.Id)
                .OrderByDescending(e => e.CreatedAtUtc)
                .ThenBy(e => device.Id)
                .Take(20))
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(e => e.LogicalDeviceId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(e => e.CreatedAtUtc).ToList());
    }

    private static (string? TypeId, string? DisplayName) ResolvePlugin(
        LogicalDevice device, IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById)
    {
        if (device.PluginInstanceId is { } pid && pluginsById.TryGetValue(pid, out var pa))
        {
            return (pa.TypeId, pa.Name);
        }
        return (null, null);
    }

    private async Task<IReadOnlyDictionary<Guid, DeviceLocationSubject>> LoadLocationSubjectsAsync(CancellationToken ct)
    {
        var rows = await readDbContext.UserPresenceDevices
            .AsNoTracking()
            .Select(row => new { row.LogicalDeviceId, row.UserId, row.DeviceKind, row.ReporterLabel })
            .ToListAsync(ct);
        return rows.ToDictionary(
            row => row.LogicalDeviceId,
            row => new DeviceLocationSubject(row.UserId, row.DeviceKind, row.ReporterLabel));
    }

    private static DeviceLocationSubject? ResolveLocationSubject(
        LogicalDevice device, IReadOnlyDictionary<Guid, DeviceLocationSubject> subjectsByDevice)
        => subjectsByDevice.TryGetValue(device.Id, out var subject) ? subject : null;

    private async Task<IReadOnlyDictionary<Guid, (string TypeId, string Name)>> LoadPluginAttributionAsync(CancellationToken ct)
    {
        var rows = await readDbContext.PluginInstances
            .AsNoTracking()
            .Select(p => new { p.Id, p.PluginTypeId, p.DisplayName })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (r.PluginTypeId, r.DisplayName));
    }

    private Task<IReadOnlySet<Guid>> ReadLostInstancesAsync(IEnumerable<LogicalDevice> devices, CancellationToken ct)
        => sessionLoss.ReadLostAsync(devices.Select(device => device.PluginInstanceId).OfType<Guid>(), ct);

    private static bool IsSessionLost(LogicalDevice device, IReadOnlySet<Guid> lostInstances)
        => device.PluginInstanceId is { } pluginInstanceId && lostInstances.Contains(pluginInstanceId);

    private static TypedDeviceSummaryResponse MapTypedSummary(LogicalDevice device, EffectiveDeviceAccessResponse access, DateTimeOffset now, Reeve.Infrastructure.Configuration.AutomationFreshnessOptions freshness, IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById, IReadOnlyDictionary<Guid, DeviceLocationSubject> subjectsByDevice, IReadOnlyDictionary<Guid, DeviceLastEventResponse> lastEvents, IReadOnlySet<Guid> lostInstances)
    {
        var lastSeen = device.CurrentState?.LastSeenAtUtc;
        var captured = device.CurrentState?.CapturedAtUtc;
        var (pluginTypeId, pluginDisplayName) = ResolvePlugin(device, pluginsById);

        var canonical = CanonicalDeviceStateReader.Read(device);
        var descriptor = CriticalCapabilityOverrides.Apply(
            ChannelLabelOverrides.Apply(
                DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson),
                device.ChannelLabels),
            device.CriticalCapabilityKeysJson);

        return new TypedDeviceSummaryResponse(
            device.Id,
            device.SourceId,
            device.FriendlyName,
            device.DeviceType,
            device.Availability.ToString(),
            device.RoomId,
            device.Room?.Name,
            null,
            null,
            null,
            captured,
            lastSeen,
            ComputeFreshness(device.Availability, lastSeen, now, Reeve.Infrastructure.Configuration.DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride), IsSessionLost(device, lostInstances)),
            device.Capabilities.Any(entity => entity.IsControllable),
            access,
            DeviceProjection.MapUnmappedProperties(canonical?.Device.UnmappedProperties),
            device.Capabilities
                .OrderBy(entity => entity.FriendlyName ?? entity.DisplayName)
                .Select(entity => new DeviceCapabilityResponse(entity.CapabilityKey, entity.FriendlyName ?? entity.DisplayName, entity.FriendlyName, entity.IsControllable, entity.Unit, DeviceProjection.ParseAllowedValues(entity.AllowedValuesJson)))
                .ToArray(),
            descriptor,
            DeviceProjection.BuildCanonicalState(canonical, descriptor),
            pluginTypeId,
            pluginDisplayName)
        {
            LocationSubject = ResolveLocationSubject(device, subjectsByDevice),
            Silent = Reeve.Infrastructure.Configuration.DeviceFreshnessLabel.IsSilent(device.DeviceType, lastSeen, now, freshness),
            RetiredAtUtc = device.RetiredAtUtc,
            BasicTilePreferences = MapBasicTilePreferences(device.BasicTilePreferences),
            ExcludeFromAverageTemperature = device.ExcludeFromAverageTemperature,
            LastEvent = lastEvents.GetValueOrDefault(device.Id),
        };
    }

    private static TypedDeviceDetailResponse MapTypedDetail(LogicalDevice device, IEnumerable<DeviceCommandLog> commandLogEntries, EffectiveDeviceAccessResponse access, DateTimeOffset now, Reeve.Infrastructure.Configuration.AutomationFreshnessOptions freshness, IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById, IReadOnlyDictionary<Guid, DeviceLocationSubject> subjectsByDevice, IReadOnlySet<Guid> lostInstances)
    {
        var lastSeen = device.CurrentState?.LastSeenAtUtc;
        var captured = device.CurrentState?.CapturedAtUtc;
        var (pluginTypeId, pluginDisplayName) = ResolvePlugin(device, pluginsById);

        var canonical = CanonicalDeviceStateReader.Read(device);
        var descriptor = CriticalCapabilityOverrides.Apply(
            ChannelLabelOverrides.Apply(
                DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson),
                device.ChannelLabels),
            device.CriticalCapabilityKeysJson);

        return new TypedDeviceDetailResponse(
            device.Id,
            device.SourceId,
            device.FriendlyName,
            device.DeviceType,
            device.Availability.ToString(),
            device.RoomId,
            device.Room?.Name,
            null,
            null,
            null,
            captured,
            lastSeen,
            ComputeFreshness(device.Availability, lastSeen, now, Reeve.Infrastructure.Configuration.DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride), IsSessionLost(device, lostInstances)),
            device.CurrentState?.RawPayloadJson?.RootElement,
            device.Capabilities.Any(entity => entity.IsControllable),
            device.Capabilities
                .OrderBy(entity => entity.FriendlyName ?? entity.DisplayName)
                .Select(entity => new DeviceCapabilityResponse(entity.CapabilityKey, entity.FriendlyName ?? entity.DisplayName, entity.FriendlyName, entity.IsControllable, entity.Unit, DeviceProjection.ParseAllowedValues(entity.AllowedValuesJson)))
                .ToArray(),
            access,
            DeviceProjection.MapUnmappedProperties(canonical?.Device.UnmappedProperties),
            commandLogEntries
                .Select(entity => new DeviceCommandLogResponse(
                    entity.Id,
                    entity.CommandName,
                    entity.Status.ToString(),
                    entity.PayloadJson,
                    entity.FailureReason,
                    entity.CreatedAtUtc,
                    entity.CompletedAtUtc))
                .ToArray(),
            descriptor,
            DeviceProjection.BuildCanonicalState(canonical, descriptor),
            pluginTypeId,
            pluginDisplayName)
        {
            LocationSubject = ResolveLocationSubject(device, subjectsByDevice),
            FreshnessTtlSecondsOverride = device.FreshnessTtlSecondsOverride,
            FreshnessTtlSecondsEffective = (int)Reeve.Infrastructure.Configuration.DeviceFreshnessLabel
                .ResolveTtl(device.DeviceType, freshness, device.FreshnessTtlSecondsOverride).TotalSeconds,
            RetiredAtUtc = device.RetiredAtUtc,
            BasicTilePreferences = MapBasicTilePreferences(device.BasicTilePreferences),
            ExcludeFromAverageTemperature = device.ExcludeFromAverageTemperature,
        };
    }

    internal static BasicTilePreferencesDto? MapBasicTilePreferences(BasicTilePreferences? preferences) =>
        preferences is null
            ? null
            : new BasicTilePreferencesDto(
                preferences.QuickAction,
                preferences.StateLine is null ? BasicTileStateLineDto.Auto : BasicTileStateLineDto.FromKeys(preferences.StateLine),
                (Reeve.Contracts.Devices.BasicTileVisibility)preferences.Visibility)
            {
                PresentsAs = (Reeve.Contracts.Devices.BasicTilePresentation)preferences.PresentsAs,
            };

    private async Task<ReplacementLookup> ReadReplacementsAsync(IEnumerable<LogicalDevice> devices,
        UserAccessContext accessContext, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ReplacementLookup.ReadAsync(readDbContext, devices, async ids =>
        {
            var viewable = ids.Where(id => ResolveAccess(accessContext, id, now).CanView).ToArray();
            if (viewable.Length > 0 && currentUserAccessor.Principal is { } principal)
            {
                var scoped = await authorizationService.FilterDevicesWithinPatScopeAsync(principal, viewable, cancellationToken);
                viewable = viewable.Where(scoped.Contains).ToArray();
            }
            return viewable.ToHashSet();
        }, cancellationToken);

    private static TypedDeviceSummaryResponse WithReplacement(TypedDeviceSummaryResponse response, LogicalDevice device,
        ReplacementLookup replacements) =>
        replacements.TryGetVisible(device, out var id, out var name)
            ? response with { ReplacedByDeviceId = id, ReplacedByFriendlyName = name }
            : response with { ReplacementRemoved = replacements.IsRemoved(device) };

    private static TypedDeviceDetailResponse WithReplacement(TypedDeviceDetailResponse response, LogicalDevice device,
        ReplacementLookup replacements) =>
        replacements.TryGetVisible(device, out var id, out var name)
            ? response with { ReplacedByDeviceId = id, ReplacedByFriendlyName = name }
            : response with { ReplacementRemoved = replacements.IsRemoved(device) };

    private static EffectiveDeviceAccessResponse ResolveAccess(UserAccessContext context, Guid deviceId, DateTimeOffset utcNow)
        => DeviceAccessContextProvider.ResolveAccess(context, deviceId, utcNow);

    private static DeviceCommandResponse MapCommand(DeviceCommandLog logEntry)
    {
        return new DeviceCommandResponse(
            logEntry.Id,
            logEntry.LogicalDeviceId,
            logEntry.CommandName,
            logEntry.Status.ToString(),
            logEntry.FailureReason,
            logEntry.CreatedAtUtc,
            logEntry.CompletedAtUtc);
    }

    private static DeviceCommandResponse CommandOutcome(DeviceCommandLog entry, string? pluginTypeId = null, Exception? cause = null) =>
        entry.Status == CommandExecutionStatus.TimedOut
            ? throw new DeviceCommandTimeoutException(entry.LogicalDeviceId, pluginTypeId, cause)
            : MapCommand(entry);

    private static async Task<DeviceCommandResponse> ReplayCommandAsync(DeviceCommandLog prior, Func<Task> refusalChecks)
    {
        if (prior.Status == CommandExecutionStatus.Failed)
        {
            await refusalChecks();
        }

        return CommandOutcome(prior);
    }

    private static DeviceSource ResolveRawSource(LogicalDevice device, DeviceSource? targetSource)
    {
        if (targetSource is not null)
        {
            return targetSource;
        }

        var activeSourceId = device.ActiveSourceId ?? throw new DeviceOfflineCommandException();
        return device.Sources.First(s => s.Id == activeSourceId);
    }

    private IInputPlugin RequireDispatchPlugin(DeviceSource source, bool typed, Guid deviceId)
    {
        var inputPlugin = pluginInstanceManager.GetInputPlugin(source.PluginInstanceId)
            ?? throw new InvalidDeviceCommandException("The plugin instance for this device is not running.");

        return typed && !inputPlugin.SupportsTypedCommands ? throw new TypedCommandsNotSupportedException(deviceId) : inputPlugin;
    }

    private static readonly TimeSpan IdempotencyWindow = TimeSpan.FromMinutes(5);

    private static readonly Guid IdempotencyNamespace = new("8f2b6c41-9d7e-4a3f-bb12-2c5e6d4a7f90");

    private static readonly Guid SourceIdempotencyNamespace = new("2a7c9d15-4b83-4f6e-9c02-7e51d3a8b6c4");

    private async Task<(DeviceCommandLog LogEntry, DeviceCommandLog? Existing)> ReserveCommandLogAsync(
        Guid deviceId,
        Guid userId,
        string commandName,
        string payloadJson,
        string? idempotencyKey,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Guid? deviceSourceId = null)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();

        if (normalizedKey is null)
        {
            var fresh = new DeviceCommandLog(Guid.NewGuid(), deviceId, userId, commandName, payloadJson, CommandExecutionStatus.Pending, now, deviceSourceId);
            dbContext.DeviceCommandLogs.Add(fresh);
            await dbContext.SaveChangesAsync(cancellationToken);
            return (fresh, null);
        }

        var commandId = DeriveCommandId(deviceId, userId, normalizedKey, deviceSourceId);
        var windowStart = now - IdempotencyWindow;

        var prior = await FindIdempotentCommandAsync(commandId, deviceId, deviceSourceId, windowStart, cancellationToken);
        if (prior is not null)
        {
            return (prior, prior);
        }

        var logEntry = new DeviceCommandLog(commandId, deviceId, userId, commandName, payloadJson, CommandExecutionStatus.Pending, now, deviceSourceId);
        dbContext.DeviceCommandLogs.Add(logEntry);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return (logEntry, null);
        }
        catch (DbUpdateException insertRace) when (insertRace.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            dbContext.Entry(logEntry).State = EntityState.Detached;
            var winner = await FindIdempotentCommandAsync(commandId, deviceId, deviceSourceId, windowStart, cancellationToken)
                ?? throw new InvalidDeviceCommandException("A duplicate command could not be resolved.");
            return (winner, winner);
        }
    }

    private Task<DeviceCommandLog?> FindIdempotentCommandAsync(
        Guid commandId,
        Guid deviceId,
        Guid? deviceSourceId,
        DateTimeOffset windowStart,
        CancellationToken cancellationToken)
    {
        var query = dbContext.DeviceCommandLogs
            .AsNoTracking()
            .Where(e => e.Id == commandId && e.LogicalDeviceId == deviceId && e.CreatedAtUtc >= windowStart);

        query = deviceSourceId is null
            ? query.Where(e => e.DeviceSourceId == null)
            : query.Where(e => e.DeviceSourceId == deviceSourceId.Value);

        return query
            .OrderByDescending(e => e.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static Guid DeriveCommandId(Guid deviceId, Guid userId, string idempotencyKey, Guid? deviceSourceId)
    {
        Span<byte> namespaceBytes = stackalloc byte[16];
        (deviceSourceId is null ? IdempotencyNamespace : SourceIdempotencyNamespace).TryWriteBytes(namespaceBytes);
        SwapGuidByteOrder(namespaceBytes);

        var name = deviceSourceId is null
            ? $"{deviceId:N}:{userId:N}:{idempotencyKey}"
            : $"{deviceId:N}:{userId:N}:{deviceSourceId.Value:N}:{idempotencyKey}";
        var keyBytes = System.Text.Encoding.UTF8.GetBytes(name);
        var buffer = new byte[16 + keyBytes.Length];
        namespaceBytes.CopyTo(buffer);
        keyBytes.CopyTo(buffer, 16);

        Span<byte> hash = stackalloc byte[20];
        System.Security.Cryptography.SHA1.HashData(buffer, hash);

        Span<byte> guidBytes = stackalloc byte[16];
        hash[..16].CopyTo(guidBytes);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        SwapGuidByteOrder(guidBytes);
        return new Guid(guidBytes);
    }

    private static void SwapGuidByteOrder(Span<byte> guid)
    {
        (guid[0], guid[3]) = (guid[3], guid[0]);
        (guid[1], guid[2]) = (guid[2], guid[1]);
        (guid[4], guid[5]) = (guid[5], guid[4]);
        (guid[6], guid[7]) = (guid[7], guid[6]);
    }

    private static string ComputeFreshness(DeviceAvailability availability, DateTimeOffset? lastSeenAtUtc, DateTimeOffset now, TimeSpan labelTtl, bool sourceSessionLost)
        => Reeve.Infrastructure.Configuration.DeviceFreshnessLabel.Compute(availability, lastSeenAtUtc, now, labelTtl, sourceSessionLost);

    private static bool IsAdapterTimeout(Exception exception, CancellationToken cancellationToken) =>
        exception is TimeoutException
        || (exception is TaskCanceledException { InnerException: TimeoutException } && !cancellationToken.IsCancellationRequested);

    private void LogCommandFailure(Exception exception, Guid deviceId, string commandName, string? pluginTypeId) =>
        logger.LogWarning(
            exception,
            "The command {CommandName} for device {DeviceId} of plugin type {PluginTypeId} failed in the plugin with {ExceptionType}.",
            commandName, deviceId, pluginTypeId ?? UnknownPluginType, exception is PooledPluginCallException { Data: var data } && data.TryGetValue(PluginCallData.ExceptionType, out var pooledType) ? pooledType : exception.GetType().Name);

    private static bool IsInfrastructureFault(Exception exception) =>
        exception is OperationCanceledException or TimeoutException or OutOfMemoryException
        || (exception is DbUpdateException && !DatabaseContention.IsSerializationFailureOrDeadlock(exception));

    private static readonly HashSet<string> PtzCommandKeys = new(StringComparer.Ordinal)
    {
        "camera.pan", "camera.tilt", "camera.zoom", "camera.ptzPreset",
        "camera.privacyShutter", "camera.livestreamPrivacy", "camera.recordingPrivacy",
        "camera.imageFlipHorizontal", "camera.imageFlipVertical", "camera.imageRotation",
        "camera.nightVision", "camera.nightVisionIllumination",
    };

    private async Task SignalPtzWindowAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        try
        {
            await ptzQuietWindow.SignalAsync(cameraId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The PTZ quiet window of camera {CameraId} could not be written; the command goes out and motion it causes may count.", cameraId);
        }
    }

    async Task<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>> Reeve.PluginAbstractions.Devices.IDeviceService.GetTypedDevicesAsync(Guid userId, CancellationToken cancellationToken) =>
        (await GetTypedDevicesAsync(userId, cancellationToken)).ToRecords();

    async Task<Reeve.Contracts.Devices.DeviceDetail> Reeve.PluginAbstractions.Devices.IDeviceService.GetTypedDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await GetTypedDeviceAsync(userId, deviceId, cancellationToken));

    async Task<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceDetail>> Reeve.PluginAbstractions.Devices.IDeviceService.GetTypedDevicesBulkAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken) =>
        (await GetTypedDevicesBulkAsync(userId, deviceIds, cancellationToken)).ToRecords();

    async Task<Reeve.Contracts.Devices.DeviceHistory> Reeve.PluginAbstractions.Devices.IDeviceService.GetDeviceHistoryAsync(Guid userId, Guid deviceId, Reeve.Contracts.Devices.DeviceHistoryFilter query, CancellationToken cancellationToken) =>
        PluginFacadeRecordMapper.ToRecord(await GetDeviceHistoryAsync(userId, deviceId, PluginFacadeRecordMapper.ToDto(query), cancellationToken));

    async Task<Reeve.Contracts.Devices.DeviceCommandResult> Reeve.PluginAbstractions.Devices.IDeviceService.SendCanonicalCommandAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken, string? idempotencyKey) =>
        PluginFacadeRecordMapper.ToRecord(await SendCanonicalCommandAsync(userId, deviceId, request, cancellationToken, idempotencyKey));

    async Task<Reeve.Contracts.Devices.DeviceCommandResult> Reeve.PluginAbstractions.Devices.IDeviceService.SendCanonicalCommandFromValuesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken, string? idempotencyKey) =>
        PluginFacadeRecordMapper.ToRecord(await SendCanonicalCommandFromValuesAsync(userId, deviceId, values, cancellationToken, idempotencyKey));

    async Task<Reeve.Contracts.Devices.DeviceCommandResult> Reeve.PluginAbstractions.Devices.IDeviceService.SetRawPropertiesAsync(Guid userId, Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken, string? idempotencyKey) =>
        PluginFacadeRecordMapper.ToRecord(await SetRawPropertiesAsync(userId, deviceId, properties, cancellationToken, idempotencyKey));
}
