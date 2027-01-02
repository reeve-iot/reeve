using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed partial class ConfigSnapshot<TRows, TState>(
    ConfigGroup group,
    Func<IReadOnlySet<Type>?, CancellationToken, Task<TRows>> load,
    Func<TRows, TState?, TState> build,
    TimeProvider time,
    ILogger<ConfigSnapshot<TRows, TState>> logger) : IConfigView<TState>, IConfigSnapshot
    where TState : class
{
    private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions HashedRows = new() { IncludeFields = true };

    private readonly Lock gate = new();
    private Task latest = Task.CompletedTask;
    private Task? waiting;
    private HashSet<Type>? waitingChanges;
    private byte[]? hash;
    private volatile TState? state;
    private volatile ConfigSnapshotStatus status = new(false, 0, null, null);

    public event Action? Changed;

    public ConfigGroup Group => group;

    public ConfigSnapshotStatus Status => status;

    public TState Current => state ?? throw new ConfigurationNotLoadedException(group.ToString());

    public TState? TryGet() => state;

    public Task ReloadAsync(CancellationToken cancellationToken) => ReloadAsync(null, cancellationToken);

    public Task ReloadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (waiting is null)
            {
                var before = latest;
                waitingChanges = changed is null ? null : [.. changed];
                waiting = UnflowedStart.Run(() => LoadAfterAsync(before));
            }
            else if (changed is null)
            {
                waitingChanges = null;
            }
            else
            {
                waitingChanges?.UnionWith(changed);
            }

            return waiting.WaitAsync(cancellationToken);
        }
    }

    private async Task LoadAfterAsync(Task before)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        HashSet<Type>? changed;
        lock (gate)
        {
            latest = waiting!;
            waiting = null;
            changed = waitingChanges;
        }

        if (await LoadAsync(state is null || status.FailedLoads > 0 ? null : changed).ConfigureAwait(false))
        {
            RaiseChanged();
        }
    }

    private async Task<bool> LoadAsync(IReadOnlySet<Type>? changedEntities)
    {
        try
        {
            using var limit = new CancellationTokenSource(LoadLimit, time);
            var rows = await load(changedEntities, limit.Token).ConfigureAwait(false);
            var loaded = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows, HashedRows));
            var changed = false;
            if (!loaded.AsSpan().SequenceEqual(hash))
            {
                var built = build(rows, state);
                changed = !ReferenceEquals(built, state);
                state = built;
                hash = loaded;
            }

            status = new ConfigSnapshotStatus(true, 0, null, null);
            return changed;
        }
        catch (Exception exception)
        {
            if (status.Error != exception.Message)
            {
                LogLoadFailed(logger, exception, group, LoadLimit);
            }

            status = new ConfigSnapshotStatus(
                state is not null, status.FailedLoads + 1, status.FailingSinceUtc ?? time.GetUtcNow(), exception.Message);
            throw;
        }
    }

    private void RaiseChanged()
    {
        foreach (var subscriber in Delegate.EnumerateInvocationList(Changed))
        {
            try
            {
                subscriber();
            }
            catch (Exception exception)
            {
                LogSubscriberFailed(logger, exception, group);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The configuration group {Group} did not load within {Limit}; this replica keeps the last state it has and tries again.")]
    private static partial void LogLoadFailed(ILogger logger, Exception exception, ConfigGroup group, TimeSpan limit);

    [LoggerMessage(Level = LogLevel.Error, Message = "A subscriber to changes of the configuration group {Group} failed.")]
    private static partial void LogSubscriberFailed(ILogger logger, Exception exception, ConfigGroup group);
}
