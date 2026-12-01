namespace Reeve.Infrastructure.Plugins.Pools;

internal interface IPoolProcess : IAsyncDisposable
{
    int ProcessId { get; }

    Stream FromPool { get; }

    Stream ToPool { get; }

    Task<int> Exited { get; }

    void Kill();
}
