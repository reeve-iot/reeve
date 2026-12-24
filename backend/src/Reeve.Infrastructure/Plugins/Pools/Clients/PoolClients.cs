using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class PoolClients(IPoolClientFactory factory, PoolClientSettings settings, TimeProvider clock, ILogger<PoolClients> logger) : IPoolClients, IPoolClientRoster, IPoolClientRemovals, IPoolClientWithdrawal, IPoolClientFaultSource, IAsyncDisposable
{
    private abstract record Held(string Fingerprint)
    {
        public sealed record Running(string Fingerprint, IPoolClient Client) : Held(Fingerprint);

        public sealed record Failed(string Fingerprint, PoolClientStatus Status) : Held(Fingerprint);
    }

    private readonly SemaphoreSlim gate = new(1, 1);

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    private bool closed;

    private readonly HashSet<string> warned = [];

    private readonly List<Func<string, Orleans.IClusterClient, Task>> removals = [];

    private TaskCompletionSource connectedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ImmutableDictionary<string, Held> held = ImmutableDictionary.Create<string, Held>(StringComparer.Ordinal);

    public PoolClientResult For(string poolId) => ResultOf(Volatile.Read(ref held).GetValueOrDefault(poolId));

    public IReadOnlySet<string> Known() => Volatile.Read(ref held).Keys.ToHashSet(StringComparer.Ordinal);

    public DateTimeOffset? SinceOf(string poolId) =>
        Volatile.Read(ref held).TryGetValue(poolId, out var current) ? StatusOf(current).Since : null;

    public Task NextConnectionAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref connectedSignal).Task.WaitAsync(cancellationToken);

    public IReadOnlyList<ConnectedPool> Connected() =>
    [
        .. Volatile.Read(ref held)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, Result: ResultOf(pair.Value)))
            .Where(entry => entry.Result is PoolClientResult.Connected)
            .Select(entry => new ConnectedPool(entry.Key, ((PoolClientResult.Connected)entry.Result).Client)),
    ];

    public IReadOnlyList<PoolClientFaultStatus> Current() =>
    [
        .. Volatile.Read(ref held)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => PoolClientFaults.Of(pair.Key, StatusOf(pair.Value)))
            .OfType<PoolClientFaultStatus>(),
    ];

    public Task ApplyAsync(IReadOnlyDictionary<string, string> wanted, CancellationToken cancellationToken) =>
        HoldAsync(wanted, closing: false, cancellationToken);

    public async Task WithdrawAsync(string poolId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RemoveAsync(poolId).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task CloseAsync() => HoldAsync(None, closing: true, CancellationToken.None);

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private async Task HoldAsync(IReadOnlyDictionary<string, string> requested, bool closing, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            closed |= closing;
            var wanted = closed ? None : requested;
            var snapshot = Volatile.Read(ref held).ToDictionary(pair => pair.Key, pair => HeldOf(pair.Value), StringComparer.Ordinal);
            WarnAboutAuthority(snapshot);
            foreach (var step in PoolClientPlan.Of(wanted, snapshot, clock.GetUtcNow(), settings.RenewBefore))
            {
                await RunAsync(step, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void WarnAboutAuthority(IReadOnlyDictionary<string, HeldClient> snapshot)
    {
        var now = clock.GetUtcNow();
        foreach (var (poolId, client) in snapshot.Where(pair => pair.Value.EndsWithAuthority(now, settings.RenewBefore)))
        {
            if (warned.Add(poolId + "/" + client.NotAfter.Ticks))
            {
                LogAuthorityEnds(logger, client.AuthorityNotAfter.ToString("u", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    private Task RunAsync(PoolClientStep step, CancellationToken cancellationToken) => step switch
    {
        PoolClientStep.Create create => CreateAsync(create.PoolId, create.Fingerprint, cancellationToken),
        PoolClientStep.Remove remove => RemoveAsync(remove.PoolId),
        _ => throw new InvalidOperationException($"The pool client step {step.GetType().Name} is not a known case."),
    };

    private async Task CreateAsync(string poolId, string fingerprint, CancellationToken cancellationToken)
    {
        var failedSince = Volatile.Read(ref held).GetValueOrDefault(poolId) is Held.Failed failure ? failure.Status.Since : clock.GetUtcNow();
        Held next;
        try
        {
            var created = await factory.CreateAsync(poolId, fingerprint, cancellationToken).ConfigureAwait(false);
            next = new Held.Running(fingerprint, created);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotCreated(logger, poolId, exception.Message);
            if (Volatile.Read(ref held).GetValueOrDefault(poolId) is Held.Running { Client.Status.State: not PoolClientState.NotCreated } running && running.Fingerprint == fingerprint)
            {
                return;
            }

            next = new Held.Failed(fingerprint, new PoolClientStatus(new PoolClientState.NotCreated(exception.Message), failedSince));
        }

        var previous = Swap(poolId, next);
        if (next is Held.Running listed)
        {
            SignalWhenConnected(listed.Client);
        }

        await RetireAsync(previous).ConfigureAwait(false);
    }

    private void SignalWhenConnected(IPoolClient client)
    {
        client.BecameConnected += SignalConnection;
        if (client.Status.State is PoolClientState.Connected)
        {
            SignalConnection();
        }
    }

    public void BeforeRemoval(Func<string, Orleans.IClusterClient, Task> handler)
    {
        lock (removals)
        {
            removals.Add(handler);
        }
    }

    private async Task RemoveAsync(string poolId)
    {
        var previous = Swap(poolId, null);
        if (previous is Held.Running running)
        {
            Func<string, Orleans.IClusterClient, Task>[] handlers;
            lock (removals)
            {
                handlers = [.. removals];
            }

            foreach (var handler in handlers)
            {
                try
                {
                    await handler(poolId, running.Client.Client).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    LogNotDisposed(logger, exception.Message);
                }
            }
        }

        await RetireAsync(previous).ConfigureAwait(false);
    }

    private Held? Swap(string poolId, Held? next)
    {
        var current = Volatile.Read(ref held);
        Volatile.Write(ref held, next is null ? current.Remove(poolId) : current.SetItem(poolId, next));
        return current.GetValueOrDefault(poolId);
    }

    private async Task RetireAsync(Held? previous)
    {
        if (previous is Held.Running running)
        {
            running.Client.BecameConnected -= SignalConnection;
            try
            {
                await running.Client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogNotDisposed(logger, exception.Message);
            }
        }
    }

    private void SignalConnection() => Interlocked.Exchange(ref connectedSignal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private static HeldClient HeldOf(Held held) => held switch
    {
        Held.Running running => new HeldClient(running.Fingerprint, running.Client.CertificateNotAfter, running.Client.AuthorityNotAfter, true),
        Held.Failed failed => new HeldClient(failed.Fingerprint, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, false),
        _ => throw new InvalidOperationException($"The held pool client {held.GetType().Name} is not a known case."),
    };

    private static PoolClientStatus StatusOf(Held held) => held switch
    {
        Held.Running running => running.Client.Status,
        Held.Failed failed => failed.Status,
        _ => throw new InvalidOperationException($"The held pool client {held.GetType().Name} is not a known case."),
    };

    private static PoolClientResult ResultOf(Held? held) => held switch
    {
        null => new PoolClientResult.Unknown(),
        Held.Running running => ResultOf(running.Client),
        Held.Failed failed => new PoolClientResult.NotConnected(failed.Status.State.Describe()),
        _ => throw new InvalidOperationException($"The held pool client {held.GetType().Name} is not a known case."),
    };

    private static PoolClientResult ResultOf(IPoolClient client) => client.Status.State switch
    {
        PoolClientState.Connected connected => new PoolClientResult.Connected(client.Client, client.Lost) { Builds = connected.Builds },
        var state => new PoolClientResult.NotConnected(state.Describe()),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} could not be created and is tried again: {Reason}")]
    private static partial void LogNotCreated(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool certificate authority ends at {EndsAt}; delete integration setting poolCluster/ca and restart the backend to issue a new one")]
    private static partial void LogAuthorityEnds(ILogger logger, string endsAt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A pool client did not stop cleanly: {Reason}")]
    private static partial void LogNotDisposed(ILogger logger, string reason);
}
