using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAbstractions;

public interface IInputPlugin : IReevePlugin
{
    Task TriggerResyncAsync(CancellationToken cancellationToken);

    /// <summary>Raw command path: the payload is handed over AS-IS, so the plugin owns any vendor translation.</summary>
    Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken);

    /// <summary>Driver-model command path: the framework passes CANONICAL intent and the driver translates it to
    /// its vendor wire form. Dormant by default — a driver must also set <see cref="SupportsTypedCommands"/>.</summary>
    Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not support typed canonical commands. " +
            "Override SendDeviceCommandAsync(string, DeviceCommand, CancellationToken) and set " +
            "SupportsTypedCommands = true to opt in to the driver-model command path (see docs/architecture/device-drivers.md).");

    /// <summary>Whether this plugin implements the typed driver-model command path. The framework dispatches a
    /// typed command ONLY when this is true, so a migrated driver must override both.</summary>
    bool SupportsTypedCommands => false;

    /// <summary>Re-reads this source on whichever replica runs the job; a replica without its lease returns NotOwner.</summary>
    /// <remarks>Never return Unreachable for a peer-owned connection. Plugins without a per-source lease never return NotOwner; a non-clustered host reads it as Unreachable. Override SupportsRedescribe to opt in.</remarks>
    ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
        => ValueTask.FromResult<RedescribeResult>(new RedescribeResult.NotSupported());

    /// <summary>Whether this plugin implements device re-description; override to true when overriding
    /// <see cref="RedescribeDeviceAsync"/>.</summary>
    bool SupportsRedescribe => false;
}
