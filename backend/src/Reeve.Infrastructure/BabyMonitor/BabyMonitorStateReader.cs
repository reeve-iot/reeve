using Microsoft.EntityFrameworkCore;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorStateReader(IConnectionMultiplexer redis, IBabyMonitorClock clock, ReeveDbContext db)
{
    public async Task<BabyMonitorStateResponse> ReadAsync(Guid profileId, CancellationToken cancellationToken)
    {
        var serverNow = await clock.NowAsync(cancellationToken);
        var redisDb = redis.GetDatabase();
        var aliveRaw = await redisDb.StringGetAsync(BabyMonitorRedisKeys.EvaluatorAlive).WaitAsync(cancellationToken);
        var aliveAt = long.TryParse(aliveRaw.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var ms)
            ? ParseUnixMilliseconds(ms) : null;
        var stateRaw = await redisDb.StringGetAsync(BabyMonitorRedisKeys.State(profileId)).WaitAsync(cancellationToken);
        var stored = BabyMonitorStateJson.TryDeserialize(stateRaw.IsNull ? null : stateRaw.ToString());
        var episode = stored?.Machine.Episode;
        var trigger = episode?.Trigger switch
        {
            BabyMonitorTrigger.Sound => BabyMonitorTriggers.Sound,
            BabyMonitorTrigger.Motion => BabyMonitorTriggers.Motion,
            _ => null,
        };
        var recent = stored?.Recent ?? [];
        var userIds = recent.Where(item => item.UserId is not null).Select(item => item.UserId!.Value)
            .Concat(episode?.AcknowledgedBy is { } id ? [id] : []).Distinct().ToArray();
        var names = userIds.Length == 0 ? new Dictionary<Guid, string>() : await db.Users.AsNoTracking()
            .Where(user => userIds.Contains(user.Id)).ToDictionaryAsync(user => user.Id, user => user.DisplayName, cancellationToken);
        var episodeResponse = episode is null || trigger is null ? null : new BabyMonitorEpisodeResponse(episode.Id, episode.StartedAt,
            trigger, episode.SoundClass, episode.LastActivityAt, episode.RingCount,
            episode.AcknowledgedAt is not null, episode.AcknowledgedBy,
            episode.AcknowledgedBy is { } acknowledgedId ? names.GetValueOrDefault(acknowledgedId) : null);
        var events = recent.Select(item => new BabyMonitorRecentEventResponse(item.At, item.Kind, item.Trigger,
            item.SoundClass, item.UserId, item.UserId is { } userId ? names.GetValueOrDefault(userId) : null, item.Reason)).ToArray();
        var health = (stored?.Health?.Reasons() ?? []).Concat(stored?.Machine.MotionStuck == true ? [BabyMonitorReasons.MotionStuck] : []).ToArray();
        return new BabyMonitorStateResponse(profileId, serverNow, aliveAt, episodeResponse, health, events)
        {
            EvaluatorLastCommittedAtUtc = stored?.LastCommittedAtUtc,
        };
    }

    private static DateTimeOffset? ParseUnixMilliseconds(long value)
    {
        try { return DateTimeOffset.FromUnixTimeMilliseconds(value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
