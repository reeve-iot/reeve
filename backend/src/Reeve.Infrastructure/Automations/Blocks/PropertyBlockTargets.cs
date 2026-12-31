using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Devices;
using ReeveWorkflow.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Automations.Blocks;

internal sealed record PropertyReading(
    LogicalDevice Device,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State,
    IReadOnlyList<AcceptedDeviceCommand> Commands);

internal static class PropertyBlockTargets
{
    public const string TargetInput = "Target";
    public const string TypeParameter = "T";
    public const string TargetDeclaration = "Property<$T>";

    public static PropertyRef ReadTarget(IReadOnlyDictionary<string, object?> inputs) =>
        inputs.TryGetValue(TargetInput, out var raw) && raw is PropertyRef target
            ? target
            : throw new ArgumentException($"Input '{TargetInput}' must be a Property.");

    public static PropertyKeyEntry ResolveKey(PropertyRef target) =>
        PropertyTargets.TryResolveKey(target.Key, out var entry)
            ? entry
            : throw new DeviceTargetException(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue,
                $"Property key '{target.Key}' is not a catalogue key a workflow can target.");

    public static async Task<DeviceType> ReadDeviceTypeAsync(PropertyRef target, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var device = await context.Services.GetRequiredService<DeviceIngestViewCache>()
            .GetAsync(target.DeviceId, cancellationToken);

        if (device is null)
            throw NotFound(target);

        return Enum.TryParse<DeviceType>(device.DeviceType, ignoreCase: true, out var type) ? type : DeviceType.Unknown;
    }

    public static async Task<IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>> ReadStateAsync(
        PropertyRef target, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        (await ReadDeviceAsync(target, context, cancellationToken)).State;

    public static async Task<PropertyReading> ReadDeviceAsync(
        PropertyRef target, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == target.DeviceId, cancellationToken);

        if (device is null || HasNoSource(device) || !await OwnerCanViewAsync(target.DeviceId, context, cancellationToken))
            throw NotFound(target);

        if (device.ActiveSourceId is null)
            throw Offline(target.DeviceId);

        var live = await context.Services.GetRequiredService<ILiveDeviceStates>().ShowLiveAsync(device, cancellationToken);

        if (!CanonicalDeviceStateReader.TryRead(device, out var state))
            throw new InvalidOperationException(
                $"Device '{target.DeviceId}' has no canonical state. Use the raw device-property block to read a vendor property.");

        var sources = device.Sources.Select(source => DeviceSourceModels.Of(source,
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson))).ToArray();
        var refusal = DeviceTargetResolver.Resolve(
            sources,
            new DeviceReference("workflow", Guid.Empty, target.Key, target.DeviceId, target.Key, null, null, DeviceReferenceKind.StateRead),
            RevalidationMode.Structural);

        if (refusal is { Severity: FindingSeverity.Error, Code: DeviceModelFindingCodes.CapabilityMissing or DeviceModelFindingCodes.ChannelMissing })
            throw new DeviceTargetException(refusal.Code, $"Property '{target.Key}' is not declared by any source of this device.");

        if (ChannelMemberKeys.TryParse(target.Key, out _, out _, out _) && !state.IsChannelDeclared(target.Key))
        {
            var detail = $"Channel property '{target.Key}' is not declared by this device.";
            throw refusal is null ? new InvalidOperationException(detail) : new DeviceTargetException(refusal.Code, detail);
        }

        return new PropertyReading(device, CanonicalDeviceStateMap.Build(state,
            DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson)),
            live.Commands);
    }

    public static async Task<DeviceCommandResponse> SendAsync(
        PropertyRef target, DeviceType deviceType, DeviceCommandValue command, WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var request = new CanonicalDeviceCommandRequest(deviceType, [command]);
        var deviceService = context.Services.GetRequiredService<IDeviceService>();
        DeviceCommandResponse result;
        try
        {
            result = await deviceService.SendCanonicalCommandAsync(context.UserId, target.DeviceId, request, cancellationToken);
        }
        catch (InvalidDeviceCommandException refusal) when (refusal.Code is not null)
        {
            throw new DeviceTargetException(refusal.Code, refusal.Message, refusal);
        }
        catch (DeviceAccessDeniedException)
        {
            if (!await OwnerCanViewAsync(target.DeviceId, context, cancellationToken))
                throw NotFound(target.DeviceId);
            throw;
        }
        catch (DeviceNotFoundException)
        {
            throw NotFound(target.DeviceId);
        }

        return string.Equals(result.Status, CommandExecutionStatus.Failed.ToString(), StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidOperationException($"Failed to set property '{target.Key}': {result.FailureReason}")
            : result;
    }

    public static bool TryReadValue(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state, string key, out object value)
    {
        value = null!;
        if (!state.TryGetValue(key, out var held) || !PropertyValues.TryToClr(held, out var clr))
            return false;
        value = clr;
        return true;
    }

    public static object Output(WorkflowBlockContext context, string output, object value) =>
        value is IReadOnlyList<string> tokens && context.Types.TryGetValue(output, out var type) && type.ElementType is not null
            ? type.CreateList(tokens)
            : value;

    private static DeviceTargetException NotFound(PropertyRef target) => NotFound(target.DeviceId);

    public static DeviceTargetException NotFound(Guid deviceId) =>
        new(WorkflowDeviceTargetCodes.DeviceNotFound, $"Device '{deviceId}' was not found.");

    public static bool HasNoSource(LogicalDevice device) => device.Sources.Count == 0;

    public static async Task<bool> OwnerCanViewAsync(Guid deviceId, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        (await context.Services.GetRequiredService<IAuthorizationService>()
            .GetEffectiveDeviceAccessAsync(context.UserId, deviceId, cancellationToken)).CanView;

    public static DeviceTargetException Offline(Guid deviceId) =>
        new(WorkflowDeviceTargetCodes.DeviceOffline,
            $"Device '{deviceId}' is offline: none of its sources is online.");
}
