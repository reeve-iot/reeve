using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Types;

internal sealed partial class PoolTypeScope(Guid bindingId, Guid subjectId, PoolTypeContext type, PoolHostServices hostServices, ScopeGrant grant, ILogger logger)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IAsyncDisposable> owned = [];
    private int running;
    private bool closed;

    public Guid BindingId => bindingId;

    public Guid SubjectId => subjectId;

    public PoolTypeContext Type => type;

    public PoolHostServices HostServices => hostServices;

    public ScopeGrant Grant => grant;

    internal TaskCompletionSource? Closing { get; set; }

    internal TeardownClock? ClosingClock { get; set; }

    public bool TryBeginCall()
    {
        lock (gate)
        {
            if (closed)
            {
                return false;
            }

            running++;
            return true;
        }
    }

    public void EndCall()
    {
        lock (gate)
        {
            running--;
            if (closed && running == 0)
            {
                drained.TrySetResult();
            }
        }
    }

    public Task BeginClose()
    {
        lock (gate)
        {
            closed = true;
            if (running == 0)
            {
                drained.TrySetResult();
            }
        }

        return drained.Task;
    }

    public async ValueTask OwnAsync(IAsyncDisposable owned)
    {
        lock (gate)
        {
            if (!closed)
            {
                this.owned.Add(owned);
                return;
            }
        }

        await DisposeLoggedAsync(owned).ConfigureAwait(false);
        throw new ObjectDisposedException(nameof(PoolTypeScope), $"The scope {bindingId:N} is closed and owns nothing more.");
    }

    internal async Task DisposeOwnedAsync(TeardownClock clock)
    {
        clock.Enter("an object owned by the scope");
        foreach (var item in TakeOwned())
        {
            await DisposeLoggedAsync(item).ConfigureAwait(false);
        }
    }

    internal IReadOnlyList<IAsyncDisposable> TakeOwned()
    {
        lock (gate)
        {
            var taken = owned.AsEnumerable().Reverse().ToArray();
            owned.Clear();
            return taken;
        }
    }

    private async Task DisposeLoggedAsync(IAsyncDisposable owned)
    {
        try
        {
            await PluginCalls.Start(_ => owned.DisposeAsync().AsTask(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogOwnedDisposeFailed(logger, exception, bindingId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing an object owned by the scope {BindingId} failed.")]
    private static partial void LogOwnedDisposeFailed(ILogger logger, Exception exception, Guid bindingId);
}
