using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using ReeveWorkflow.Abstractions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Automations.Blocks;

internal static class RawDevicePropertyHelper
{
    internal static async Task<(LogicalDevice Device, CanonicalDeviceState State)> ReadAsync(
        Guid deviceId,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);

        if (device is null || PropertyBlockTargets.HasNoSource(device)
            || !await PropertyBlockTargets.OwnerCanViewAsync(deviceId, context, cancellationToken))
            throw new DeviceTargetException(WorkflowDeviceTargetCodes.DeviceNotFound, $"Device '{deviceId}' was not found.");

        if (device.ActiveSourceId is null)
            throw PropertyBlockTargets.Offline(deviceId);

        await context.Services.GetRequiredService<ILiveDeviceStates>().ShowLiveAsync(device, cancellationToken);

        if (!CanonicalDeviceStateReader.TryRead(device, out var state))
            throw new InvalidOperationException($"Device '{deviceId}' has no canonical state to read raw properties from.");

        return (device, state);
    }

    internal static Guid ResolveDeviceId(IReadOnlyDictionary<string, object?> inputs, string portName)
    {
        if (!inputs.TryGetValue(portName, out var deviceObj) || deviceObj is null)
            throw new ArgumentException($"Input '{portName}' is required.");

        return DevicePortInputs.TryReadId(deviceObj, out var deviceId)
            ? deviceId
            : throw new ArgumentException(DevicePortInputs.Refusal(portName));
    }

    internal static string ResolveRawKey(IReadOnlyDictionary<string, object?> inputs)
    {
        if (!inputs.TryGetValue("PropertyKey", out var keyObj) || keyObj is not string key || string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Config 'PropertyKey' is required and must be a non-empty vendor property key.");
        return key;
    }
}

public sealed class GetRawDevicePropertyBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var deviceId = RawDevicePropertyHelper.ResolveDeviceId(inputs, "Device");
        var key = RawDevicePropertyHelper.ResolveRawKey(inputs);

        var (_, state) = await RawDevicePropertyHelper.ReadAsync(deviceId, context, cancellationToken);

        var property = state.Device.UnmappedProperties?
            .FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));

        if (property is null)
            throw new KeyNotFoundException($"Unmapped vendor property '{key}' was not found on device '{deviceId}'.");

        return new Dictionary<string, object?> { ["Value"] = property.CurrentValue };
    }
}

public sealed class GetRawDevicePropertyBlockFactory : IWorkflowBlockFactory
{
    private const string ValueField = "Value";
    private const string DeviceField = "Device";

    public string BlockTypeId => "GetRawDeviceProperty";
    public string DisplayName => "Get Raw Device Property (Advanced)";
    public string Description => "Reads a raw, unmapped vendor property by its vendor key — for properties with no canonical capability (advanced).";
    public string Category => "Devices (Advanced)";
    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(DeviceField, DeviceField, ReevePorts.Device, true)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition(ValueField, ValueField, PortValueType.Of("String?"), true)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(DeviceField, DeviceField, ConfigFieldType.String, Required: false,
            Description: "The device to read (overridden by a wired Device input)."),
        new BlockConfigFieldDefinition("PropertyKey", "Vendor Property Key", ConfigFieldType.String, Required: true,
            Description: "The raw vendor key of the unmapped property to read.")
    ];

    public IWorkflowBlockPlugin Create() => new GetRawDevicePropertyBlock();
}

public sealed class SetRawDevicePropertyBlock : IWorkflowBlockPlugin
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var deviceId = RawDevicePropertyHelper.ResolveDeviceId(inputs, "DeviceId");
        var key = RawDevicePropertyHelper.ResolveRawKey(inputs);

        if (!inputs.TryGetValue("Value", out var rawValue))
            throw new ArgumentException("Input 'Value' is required.");

        var properties = new Dictionary<string, JsonElement> { [key] = JsonSerializer.SerializeToElement(rawValue, SerializerOptions) };
        var deviceService = context.Services.GetRequiredService<IDeviceService>();
        DeviceCommandResponse result;
        try
        {
            result = await deviceService.SetRawPropertiesAsync(context.UserId, deviceId, properties, cancellationToken);
        }
        catch (DeviceNotFoundException notFound)
        {
            throw new DeviceTargetException(WorkflowDeviceTargetCodes.DeviceNotFound, notFound.Message, notFound);
        }
        catch (DeviceOfflineCommandException)
        {
            throw PropertyBlockTargets.Offline(deviceId);
        }
        catch (DeviceAccessDeniedException)
        {
            if (!await PropertyBlockTargets.OwnerCanViewAsync(deviceId, context, cancellationToken))
                throw PropertyBlockTargets.NotFound(deviceId);
            throw;
        }

        if (string.Equals(result.Status, CommandExecutionStatus.Failed.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Failed to set raw device property '{key}': {result.FailureReason}");

        return new Dictionary<string, object?>
        {
            ["Status"] = result.Status,
            ["CommandLogId"] = result.CommandLogId.ToString("D", CultureInfo.InvariantCulture)
        };
    }
}

public sealed class SetRawDevicePropertyBlockFactory : IWorkflowBlockFactory
{
    private const string ValueField = "Value";
    private const string DeviceField = "Device";

    public string BlockTypeId => "SetRawDeviceProperty";
    public string DisplayName => "Set Raw Device Property (Advanced)";
    public string Description => "Writes a writable unmapped vendor property, or a controllable capability, by its key with the value passed through uncoerced, as the run owner (advanced).";
    public string Category => "Devices (Advanced)";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("DeviceId", DeviceField, ReevePorts.Device, true),
        new BlockPortDefinition(ValueField, ValueField, PortValueType.String, false)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Status", "Status", PortValueType.String, false),
        new BlockPortDefinition("CommandLogId", "Command Log ID", PortValueType.String, false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("DeviceId", DeviceField, ConfigFieldType.String, Required: false,
            Description: "The device to control."),
        new BlockConfigFieldDefinition("PropertyKey", "Vendor Property Key", ConfigFieldType.String, Required: true,
            Description: "The key of a writable unmapped property, or of a controllable capability, of the device."),
        new BlockConfigFieldDefinition(ValueField, ValueField, ConfigFieldType.String, Required: false,
            Description: "The value to write, passed through without coercion.")
    ];

    public IWorkflowBlockPlugin Create() => new SetRawDevicePropertyBlock();
}
