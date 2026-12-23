using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class CoreOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.HealthGet);
        operations.Answered(NativeOperations.InputCommand, InstanceContracts.Input, InstanceContracts.InputTypedCommands);
        operations.Answered(NativeOperations.InputCommandRaw, InstanceContracts.Input);
        operations.Answered(NativeOperations.InputResync, InstanceContracts.Input);
        operations.Handle(NativeOperations.HealthReport, (host, health, _) =>
        {
            host.Plugin!.Report(health);
            return Task.CompletedTask;
        });
    }
}

internal sealed partial class NativePlugin : IInputPlugin
{
    public bool SupportsTypedCommands => type.Answers(NativeOperations.InputCommand);

    public Task TriggerResyncAsync(CancellationToken cancellationToken) =>
        AskAsync(NativeOperations.InputResync, Empty.Value, cancellationToken);

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        AskAsync(NativeOperations.InputCommandRaw, new InputCommandRawRequest(deviceSourceId, commandName, payloadJson), cancellationToken);

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        AskAsync(NativeOperations.InputCommand, new InputCommandRequest(deviceSourceId, command), cancellationToken);
}
