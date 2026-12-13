using System.Text.Json.Serialization.Metadata;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledInputPlugin(IPooledInstance owner, IReadOnlySet<string> contracts) : PooledPluginProxy(owner), IInputPlugin
{
    public bool SupportsTypedCommands => contracts.Contains(InstanceContracts.InputTypedCommands);

    public bool SupportsRedescribe => contracts.Contains(InstanceContracts.InputRedescribe);

    public Task TriggerResyncAsync(CancellationToken cancellationToken) =>
        CallAsync(InputTargets.Resync, new ResyncRequest(Owner.InstanceId, ForwardedPluginCall.IsRunning), PoolPluginJson.Default.ResyncRequest, cancellationToken);

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        CallAsync(
            InputTargets.Command,
            new RawCommandRequest(Owner.InstanceId, deviceSourceId, commandName, payloadJson, ForwardedPluginCall.IsRunning),
            PoolPluginJson.Default.RawCommandRequest,
            cancellationToken);

    public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        CallAsync(
            InputTargets.TypedCommand,
            new TypedCommandRequest(Owner.InstanceId, deviceSourceId, command, ForwardedPluginCall.IsRunning),
            PoolPluginJson.Default.TypedCommandRequest,
            cancellationToken);

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        var answer = await Owner.CallAsync(
            InputTargets.Redescribe,
            new RedescribeRequest(Owner.InstanceId, sourceId, options),
            PoolPluginJson.Default.RedescribeRequest,
            PoolPluginJson.Default.RedescribeAnswer,
            PoolDeadlines.Call,
            ct).ConfigureAwait(false);
        return answer.Kind switch
        {
            RedescribeAnswer.Described => new RedescribeResult.Described(answer.Devices ?? [], answer.ReplacesSourceIds, answer.Replacements),
            RedescribeAnswer.Unreachable => new RedescribeResult.Unreachable(PoolCallLimits.CutMessage(answer.Reason) ?? string.Empty),
            RedescribeAnswer.NotOwner => new RedescribeResult.NotOwner(),
            RedescribeAnswer.NotSupported => new RedescribeResult.NotSupported(PoolCallLimits.CutMessage(answer.Reason)),
            _ => throw new PooledPluginCallException(PluginCallCodes.PluginFailed, $"The plugin answered a redescribe result of the unknown kind '{PoolCallLimits.CutMessage(answer.Kind)}'."),
        };
    }

    private Task<PoolEmpty> CallAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, CancellationToken cancellationToken) =>
        Owner.CallAsync(target, request, requestInfo, PoolProtocolJson.Default.PoolEmpty, PoolDeadlines.Call, cancellationToken);
}
