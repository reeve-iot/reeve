using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class PoolClients(IPoolClientFactory factory, TimeProvider clock, ILogger<PoolClients> logger) : IPoolClients, IPoolClientFaultSource, IAsyncDisposable
{
    private abstract record Held(string Fingerprint)
    {
        public sealed record Running(string Fingerprint, IPoolClient Client) : Held(Fingerprint);

        public sealed record Failed(string Fingerprint, PoolClientStatus Status) : Held(Fingerprint);
    }

    private readonly SemaphoreSlim gate = new(1, 1);

    private ImmutableDictionary<string, Held> held = ImmutableDictionary.Create<string, Held>(StringComparer.Ordinal);

    public PoolClientResult For(string poolId) => ResultOf(Volatile.Read(ref held).GetValueOrDefault(poolId));

    public IReadOnlyList<PoolClientFaultStatus> Current() =>
    [
        .. Volatile.Read(ref held)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => PoolClientFaults.Of(pair.Key, StatusOf(pair.Value)))
            .OfType<PoolClientFaultStatus>(),
    ];

    public async Task ApplyAsync(IReadOnlyDictionary<string, string> wanted, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var running = Volatile.Read(ref held)
                .Where(pair => pair.Value is Held.Running)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Fingerprint, StringComparer.Ordinal);
            var stale = Volatile.Read(ref held).Keys.Where(poolId => !running.ContainsKey(poolId) && !wanted.ContainsKey(poolId)).ToList();
            foreach (var poolId in stale)
            {
                Swap(poolId, null);
            }

            foreach (var step in PoolClientPlan.Of(wanted, running))
            {
                await RunAsync(step, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ApplyAsync(new Dictionary<string, string>(), CancellationToken.None).ConfigureAwait(false);
        gate.Dispose();
    }

    private Task RunAsync(PoolClientStep step, CancellationToken cancellationToken) => step switch
    {
        PoolClientStep.Create create => CreateAsync(create.PoolId, create.Fingerprint, cancellationToken),
        PoolClientStep.Replace replace => CreateAsync(replace.PoolId, replace.Fingerprint, cancellationToken),
        PoolClientStep.Remove remove => RemoveAsync(remove.PoolId),
        _ => throw new InvalidOperationException($"The pool client step {step.GetType().Name} is not a known case."),
    };

    private async Task CreateAsync(string poolId, string fingerprint, CancellationToken cancellationToken)
    {
        var failedSince = Volatile.Read(ref held).GetValueOrDefault(poolId) is Held.Failed failure ? failure.Status.Since : clock.GetUtcNow();
        Held next;
        try
        {
            next = new Held.Running(fingerprint, await factory.CreateAsync(poolId, fingerprint, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotCreated(logger, poolId, exception.Message);
            next = new Held.Failed(fingerprint, new PoolClientStatus(new PoolClientState.NotCreated(exception.Message), failedSince));
        }

        await RetireAsync(Swap(poolId, next)).ConfigureAwait(false);
    }

    private async Task RemoveAsync(string poolId) => await RetireAsync(Swap(poolId, null)).ConfigureAwait(false);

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
        Held.Failed failed => new PoolClientResult.NotConnected(Describe(failed.Status.State)),
        _ => throw new InvalidOperationException($"The held pool client {held.GetType().Name} is not a known case."),
    };

    private static PoolClientResult ResultOf(IPoolClient client) => client.Status.State switch
    {
        PoolClientState.Connected => new PoolClientResult.Connected(client.Client),
        PoolClientState.BuildMismatch mismatch => new PoolClientResult.BuildMismatch(mismatch.Expected, mismatch.Actual),
        var state => new PoolClientResult.NotConnected(Describe(state)),
    };

    private static string Describe(PoolClientState state) => state switch
    {
        PoolClientState.Connecting => "the client is still connecting",
        PoolClientState.Connected => "the client is connected",
        PoolClientState.NoGateway => "the pool has no active gateway",
        PoolClientState.Unreachable unreachable => $"the gateway {string.Join(", ", unreachable.Gateways)} cannot be reached",
        PoolClientState.BuildMismatch mismatch => $"the pool runs build {mismatch.Actual}, this backend runs build {mismatch.Expected}",
        PoolClientState.Unreadable unreadable => $"the membership of the pool cannot be read: {unreadable.Reason}",
        PoolClientState.NotCreated notCreated => $"the client could not be created: {notCreated.Reason}",
        _ => throw new InvalidOperationException($"The pool client state {state.GetType().Name} is not a known case."),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} could not be created and is tried again: {Reason}")]
    private static partial void LogNotCreated(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A pool client did not stop cleanly: {Reason}")]
    private static partial void LogNotDisposed(ILogger logger, string reason);
}
