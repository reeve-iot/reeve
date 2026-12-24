using Microsoft.Extensions.Logging;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

internal sealed class FakePoolClient(string poolId, string fingerprint, DateTimeOffset now, Action<FakePoolClient>? whenStatusIsFirstRead = null) : IPoolClient
{
    public string PoolId { get; } = poolId;

    public string Fingerprint { get; } = fingerprint;

    public bool Disposed { get; private set; }

    public IClusterClient Client { get; } = Substitute.For<IClusterClient>();

    public PoolClientStatus Status
    {
        get
        {
            var read = status;
            Interlocked.Exchange(ref whenFirstRead, null)?.Invoke(this);
            return read;
        }
        set => status = value;
    }

    private PoolClientStatus status = new(new PoolClientState.Connecting(), now);

    private Action<FakePoolClient>? whenFirstRead = whenStatusIsFirstRead;

    public CancellationToken Lost { get; set; }

    public event Action? BecameConnected;

    public void RaiseConnected() => BecameConnected?.Invoke();

    public DateTimeOffset CertificateNotAfter { get; set; } = now.AddYears(1);

    public DateTimeOffset AuthorityNotAfter { get; set; } = now.AddYears(10);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class ViewBackedPoolClient(PoolClientView view, DateTimeOffset now) : IPoolClient
{
    public IClusterClient Client { get; } = Substitute.For<IClusterClient>();

    public PoolClientStatus Status => view.Status;

    public CancellationToken Lost => view.Lost;

    public event Action? BecameConnected
    {
        add => view.BecameConnected += value;
        remove => view.BecameConnected -= value;
    }

    public DateTimeOffset CertificateNotAfter { get; } = now.AddYears(1);

    public DateTimeOffset AuthorityNotAfter { get; } = now.AddYears(10);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class ViewBackedPoolClientFactory(PoolClientView view, TimeProvider clock) : IPoolClientFactory
{
    public Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken) =>
        Task.FromResult<IPoolClient>(new ViewBackedPoolClient(view, clock.GetUtcNow()));
}

internal sealed class FakePoolClientFactory(TimeProvider clock) : IPoolClientFactory
{
    private readonly List<FakePoolClient> created = [];

    public IReadOnlyList<FakePoolClient> Created
    {
        get
        {
            lock (created)
            {
                return [.. created];
            }
        }
    }

    public Func<string, Exception?> Refusal { get; set; } = _ => null;

    public Action<FakePoolClient>? WhenStatusIsFirstRead { get; set; }

    public Action<FakePoolClient>? WhenCreated { get; set; }

    public Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken)
    {
        if (Refusal(poolId) is { } refusal)
        {
            return Task.FromException<IPoolClient>(refusal);
        }

        var client = new FakePoolClient(poolId, tokenFingerprint, clock.GetUtcNow(), WhenStatusIsFirstRead);
        WhenCreated?.Invoke(client);
        lock (created)
        {
            created.Add(client);
        }

        return Task.FromResult<IPoolClient>(client);
    }
}

internal sealed class RecordingLogger : ILogger
{
    private readonly List<(LogLevel Level, string Message)> entries = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (entries)
            {
                return [.. entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (entries)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public RecordingLogger Inner { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Inner.Log(logLevel, eventId, state, exception, formatter);
}
