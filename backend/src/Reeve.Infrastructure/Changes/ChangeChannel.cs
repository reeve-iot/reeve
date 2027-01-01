using Microsoft.Extensions.Logging;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Changes;

public sealed partial class ChangeChannel(
    IEnumerable<IConfigSnapshot> snapshots,
    IEnumerable<IReplicaChangeFollower> replicaFollowers,
    IEnumerable<IWriterChangeFollower> writerFollowers,
    IClusterBus bus,
    TimeProvider time,
    ILogger<ChangeChannel> logger) : IChangeChannel
{
    private static readonly TimeSpan ReloadWait = TimeSpan.FromSeconds(5);

    public async Task PublishAsync(ChangeSet changes, CancellationToken ct)
    {
        var sending = Concerns(changes)
            ? bus.PublishAsync(ClusterChannels.Changes, ChangeMessage.Of(changes), CancellationToken.None)
            : Task.CompletedTask;
        await ApplyToReplicaAsync(changes, ct).ConfigureAwait(false);
        var reloads = new List<Task>();
        foreach (var group in changes.Groups)
        {
            var entities = changes.EntitiesOf(group);
            if (NoWriterWaitsFor(group))
            {
                _ = UnflowedStart.Run(() => ReloadForWriterAsync(group, entities, CancellationToken.None));
            }
            else
            {
                reloads.Add(ReloadForWriterAsync(group, entities, ct));
            }
        }

        await Task.WhenAll(reloads).ConfigureAwait(false);
        foreach (var follower in writerFollowers)
        {
            var taken = TakenBy(follower.Kinds, changes);
            if (taken.Count > 0)
            {
                await FollowAsync(follower, () => follower.ApplyAsync(taken, ct)).ConfigureAwait(false);
            }
        }

        if (changes.Groups.Any(group => !NoWriterWaitsFor(group)))
        {
            await sending.ConfigureAwait(false);
        }
        else
        {
            _ = ReportUnsentAsync(sending, changes);
        }
    }

    internal async Task ReceiveAsync(ChangeMessage message, CancellationToken ct)
    {
        var changes = message.Read();
        await ApplyToReplicaAsync(changes, ct).ConfigureAwait(false);
        _ = ReloadReceivedAsync(changes);
    }

    private async Task ReloadReceivedAsync(ChangeSet changes) =>
        await Task.WhenAll(changes.Groups.SelectMany(group => snapshots
                .Where(snapshot => snapshot.Group == group)
                .Select(snapshot => snapshot.ReloadAsync(changes.EntitiesOf(group), CancellationToken.None))))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        foreach (var follower in replicaFollowers)
        {
            await FollowAsync(follower, () => follower.ReconcileAsync(ct)).ConfigureAwait(false);
        }

        await Task.WhenAll(snapshots.Select(snapshot => snapshot.ReloadAsync(ct))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static bool NoWriterWaitsFor(ConfigGroup group) =>
        group is ConfigGroup.Alerts or ConfigGroup.Deployments or ConfigGroup.Deliveries or ConfigGroup.Upkeep
            or ConfigGroup.References;

    private static List<Change> TakenBy(IReadOnlySet<ChangeKind> kinds, ChangeSet changes) =>
        changes.Changes.Where(change => kinds.Contains(change.Kind)).ToList();

    private bool Concerns(ChangeSet changes) =>
        changes.Groups.Count > 0 || replicaFollowers.Any(follower => TakenBy(follower.Kinds, changes).Count > 0);

    private async Task ApplyToReplicaAsync(ChangeSet changes, CancellationToken ct)
    {
        foreach (var follower in replicaFollowers)
        {
            var taken = TakenBy(follower.Kinds, changes);
            if (taken.Count > 0)
            {
                await FollowAsync(follower, () => follower.ApplyAsync(taken, ct)).ConfigureAwait(false);
            }
        }
    }

    private async Task ReportUnsentAsync(Task sending, ChangeSet changes)
    {
        try
        {
            await sending.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogSendFailed(
                logger, exception, string.Join(", ", changes.Groups),
                string.Join(", ", changes.Changes.Select(change => change.Kind).Distinct()));
        }
    }

    private async Task FollowAsync(object follower, Func<Task> follow)
    {
        try
        {
            await follow().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogFollowerFailed(logger, exception, follower.GetType().Name);
        }
    }

    private async Task ReloadForWriterAsync(ConfigGroup group, IReadOnlySet<Type>? entities, CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(snapshots.Where(snapshot => snapshot.Group == group)
                    .Select(snapshot => snapshot.ReloadAsync(entities, ct)))
                .WaitAsync(ReloadWait, time, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReloadMissed(logger, exception, group);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The configuration group {Group} was saved, but this replica did not wait for its reload; the change applies here with the next load.")]
    private static partial void LogReloadMissed(ILogger logger, Exception exception, ConfigGroup group);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A change of the configuration groups [{Groups}] and of [{Kinds}] was saved, but the other replicas could not be told.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, string groups, string kinds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Follower} could not follow a saved change.")]
    private static partial void LogFollowerFailed(ILogger logger, Exception exception, string follower);
}
