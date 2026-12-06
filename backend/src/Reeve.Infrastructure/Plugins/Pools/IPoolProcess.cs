namespace Reeve.Infrastructure.Plugins.Pools;

internal interface IPoolProcess : IAsyncDisposable
{
    int ProcessId { get; }

    Stream FromPool { get; }

    Stream ToPool { get; }

    Task<int> Exited { get; }

    IReadOnlyList<string> LastOutputLines { get; }

    long DroppedOutputLines { get; }

    void Kill();
}
