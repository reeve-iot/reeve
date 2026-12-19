using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class RecordingScopeHost : IScopeHost
{
    private readonly Lock gate = new();
    private readonly List<(byte[] Opening, bool Describe)> opened = [];
    private readonly List<Guid> closed = [];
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

    public async Task OpenedAsync(int count)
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
            return describe ? answer : ReadOnlyMemory<byte>.Empty;
        }
    }

    public Task CloseAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            closed.Add(bindingId);
        }

        leaving.Release();
        return Task.CompletedTask;
    }
}
