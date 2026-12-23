using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class RecordingScopeHost : IScopeHost
{
    private readonly Lock gate = new();
    private readonly List<(byte[] Opening, bool Describe)> opened = [];
    private readonly List<Guid> closed = [];
    private readonly List<string> events = [];
    private readonly List<string> released = [];
    private PoolCallException? refusal;
    private ReadOnlyMemory<byte> answer;
    private readonly SemaphoreSlim entered = new(0);
    private readonly SemaphoreSlim leaving = new(0);
    private Task? gate_;

    public IReadOnlyList<(byte[] Opening, bool Describe)> Opened
    {
        get
        {
            lock (gate)
            {
                return [.. opened];
            }
        }
    }

    public IReadOnlyList<string> Events
    {
        get
        {
            lock (gate)
            {
                return [.. events];
            }
        }
    }

    public IReadOnlyList<Guid> Closed
    {
        get
        {
            lock (gate)
            {
                return [.. closed];
            }
        }
    }

    public async Task OpenedAsync(params Task[] opens)
    {
        var firstToEnd = await Task.WhenAny([EnteredAsync(opens.Length), .. opens]).ConfigureAwait(false);
        await firstToEnd.ConfigureAwait(false);
    }

    private async Task EnteredAsync(int count)
    {
        for (var seen = 0; seen < count; seen++)
        {
            await entered.WaitAsync().ConfigureAwait(false);
        }
    }

    public Task ClosedAsync() => leaving.WaitAsync();

    public void RefuseWith(PoolCallException? exception)
    {
        lock (gate)
        {
            refusal = exception;
        }
    }

    public void AnswerDescribeWith(ReadOnlyMemory<byte> bytes)
    {
        lock (gate)
        {
            answer = bytes;
        }
    }

    public void HoldOpensUntil(Task release)
    {
        lock (gate)
        {
            gate_ = release;
        }
    }

    public async Task<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> opening, bool describe, CancellationToken cancellationToken)
    {
        Task? holding;
        lock (gate)
        {
            if (refusal is { } refused)
            {
                throw refused;
            }

            opened.Add((opening.ToArray(), describe));
            holding = gate_;
        }

        entered.Release();

        if (holding is not null)
        {
            await holding.ConfigureAwait(false);
        }

        lock (gate)
        {
            events.Add("opened");
            return describe ? answer : ReadOnlyMemory<byte>.Empty;
        }
    }

    public IReadOnlyList<string> Released
    {
        get
        {
            lock (gate)
            {
                return [.. released];
            }
        }
    }

    public CancellationTokenSource Ended { get; } = new();

    public CancellationToken EndedOf(Guid bindingId) => Ended.Token;

    public Task ReleaseAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            released.Add(pluginTypeId);
        }

        return Task.CompletedTask;
    }

    public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            closed.Add(bindingId);
            events.Add("closed:" + bindingId.ToString("N"));
        }

        leaving.Release();
        return Task.CompletedTask;
    }
}
