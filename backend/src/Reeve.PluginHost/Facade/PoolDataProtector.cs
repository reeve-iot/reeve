using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDataProtector(Guid instanceId, HostCalls calls) : IPluginDataProtector
{
    public byte[] Protect(byte[] plaintext) => Call(BaselineTargets.Protect, plaintext);

    public byte[] Unprotect(byte[] protectedData) => Call(BaselineTargets.Unprotect, protectedData);

    private byte[] Call(string target, byte[] data) =>
        calls.Blocking(
                target,
                new ProtectRequest(instanceId, data),
                PoolPluginJson.Default.ProtectRequest,
                PoolPluginJson.Default.ProtectResponse)
            .Data;
}
