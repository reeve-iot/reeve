using System.Diagnostics.CodeAnalysis;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class PoolHandlerRegistry(CancellationToken ended = default) : IPoolHandlers
{
    private readonly Dictionary<string, PoolRequestHandler> handlers = [];
    private bool sealedForRegistration;

    public CancellationToken Ended { get; } = ended;

    public void Handle(string target, PoolRequestHandler handler)
    {
        lock (handlers)
        {
            if (sealedForRegistration)
            {
                throw new InvalidOperationException("Handlers must be registered before the session runs.");
            }

            if (!handlers.TryAdd(target, handler))
            {
                throw new ArgumentException($"A handler for '{target}' is already registered.", nameof(target));
            }
        }
    }

    public void Seal()
    {
        lock (handlers)
        {
            sealedForRegistration = true;
        }
    }

    public bool TryFind(string target, [NotNullWhen(true)] out PoolRequestHandler? handler)
    {
        lock (handlers)
        {
            return handlers.TryGetValue(target, out handler);
        }
    }
}
