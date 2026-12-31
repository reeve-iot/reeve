namespace Reeve.PluginHost.Native;

internal sealed class AskedOnce
{
    private readonly Lock gate = new();
    private Task last = Task.CompletedTask;

    public Task<T> Share<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (last is not Task<T> { IsCompleted: false } running)
            {
                running = ask();
                last = running;
            }

            return running.WaitAsync(cancellationToken);
        }
    }

    public async Task InTurnAsync<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
    {
        Task running;
        while (!TryBegin(ask, out running))
        {
            await Task.WhenAny(running).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool TryBegin<T>(Func<Task<T>> ask, out Task running)
    {
        lock (gate)
        {
            var free = last.IsCompleted;
            running = free ? last = ask() : last;
            return free;
        }
    }
}
