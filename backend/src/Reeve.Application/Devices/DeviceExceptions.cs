namespace Reeve.Application.Devices;

public sealed class DeviceNotFoundException(Guid deviceId) : Exception($"Device '{deviceId}' was not found.")
{
    public Guid DeviceId { get; } = deviceId;
}

public sealed class DeviceAccessDeniedException(Guid deviceId) : Exception($"Access to device '{deviceId}' is denied.")
{
    public Guid DeviceId { get; } = deviceId;
}

public class InvalidDeviceCommandException(string message, string? code = null) : Exception(message)
{
    public string? Code { get; } = code;
}

public sealed class DeviceOfflineCommandException()
    : InvalidDeviceCommandException("The device is offline: none of its sources is reachable.");

public sealed class TypedCommandsNotSupportedException(Guid deviceId) : Exception($"The plugin for device '{deviceId}' does not yet accept canonical commands.")
{
    public Guid DeviceId { get; } = deviceId;
}

public sealed class DeviceCommandTimeoutException(Guid deviceId, string? pluginTypeId, Exception? innerException = null)
    : Exception(Describe(deviceId, pluginTypeId), innerException)
{
    public static string Describe(Guid deviceId, string? pluginTypeId) =>
        $"The device adapter{(pluginTypeId is null ? "" : $" ('{pluginTypeId}')")} did not respond in time for device '{deviceId}'. The device may be offline or unreachable, and the command may still have been carried out.";

    public Guid DeviceId { get; } = deviceId;

    public string? PluginTypeId { get; } = pluginTypeId;
}
