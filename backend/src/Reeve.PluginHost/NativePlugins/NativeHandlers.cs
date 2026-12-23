using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.NativePlugins;

internal sealed class NativeHandlers(IPoolHandlers served, Func<PoolRequestContext, NativeUse?> find) : IPoolHandlers
{
    public CancellationToken Ended => served.Ended;

    public void Handle(string target, PoolRequestHandler handler) =>
        served.Handle(target, (context, payload, cancellationToken) =>
            find(context) is { } use ? use.ForwardAsync(context, payload, cancellationToken) : handler(context, payload, cancellationToken));
}
