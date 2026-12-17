using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

internal sealed class RoutedHandlers(IPoolHandlers served, IPoolHandlers reserved, IReadOnlySet<string> reservedTargets) : IPoolHandlers
{
    public CancellationToken Ended => served.Ended;

    public void Handle(string target, PoolRequestHandler handler) =>
        (reservedTargets.Contains(target) ? reserved : served).Handle(target, handler);
}
