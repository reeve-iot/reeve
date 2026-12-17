using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

internal sealed class StartedSiloLifecycle : ISiloLifecycle
{
    private readonly List<ILifecycleObserver> observers = [];

    public int HighestCompletedStage => 0;

    public int LowestStoppedStage => 0;

    public IDisposable Subscribe(string observerName, int stage, ILifecycleObserver observer)
    {
        observers.Add(observer);
        return new Unsubscription(observers, observer);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var observer in observers.ToList())
        {
            await observer.OnStart(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class Unsubscription(List<ILifecycleObserver> observers, ILifecycleObserver observer) : IDisposable
    {
        public void Dispose() => observers.Remove(observer);
    }
}
