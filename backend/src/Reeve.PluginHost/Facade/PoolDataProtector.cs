using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDataProtector(Guid instanceId, IPoolCaller host) : IPluginDataProtector
{
    public byte[] Protect(byte[] plaintext) => Call(HostTargets.Protect, plaintext);

    public byte[] Unprotect(byte[] protectedData) => Call(HostTargets.Unprotect, protectedData);

    private byte[] Call(string target, byte[] data) =>
        host.CallAsync(
                target,
                new ProtectRequest(instanceId, data),
                PoolPluginJson.Default.ProtectRequest,
                PoolPluginJson.Default.ProtectResponse,
                PoolHostServices.OptionsFor(instanceId),
                CancellationToken.None)
            .GetAwaiter()
            .GetResult()
            .Data;
}
