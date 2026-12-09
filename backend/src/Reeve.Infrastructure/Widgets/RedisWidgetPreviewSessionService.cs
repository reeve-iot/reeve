using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Widgets;

public sealed partial class RedisWidgetPreviewSessionService(
    IConnectionMultiplexer redis,
    IOptions<WidgetGalleryOptions> options,
    ILogger<RedisWidgetPreviewSessionService> logger,
    ISystemClock clock) : IWidgetPreviewSessionService
{
    private readonly IDatabase db = redis.GetDatabase();
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptionsDefaults.CanonicalWire;

    internal static string SessionKey(Guid sessionId) => $"widgetpreview:{sessionId:D}";

    internal static string UserIndexKey(Guid userId) => $"widgetpreview:user:{userId:D}";

    internal const string SequenceKey = "widgetpreview:seq";

    public async Task<WidgetPreviewSessionDto> CreateAsync(Guid userId, Guid repoId, string widgetId, CancellationToken cancellationToken = default)
    {
        var opts = options.Value;
        var now = clock.UtcNow;
        var ttl = TimeSpan.FromMinutes(opts.PreviewSessionTtlMinutes);
        var expires = now.Add(ttl);

        var sessionId = Guid.NewGuid();
        var dto = new WidgetPreviewSessionDto(sessionId, userId, repoId, widgetId, now, expires);

        await db.StringSetAsync(SessionKey(sessionId), JsonSerializer.Serialize(dto, JsonOpts), ttl);

        var sequence = db.CreateTransaction();
        _ = sequence.StringSetAsync(SequenceKey, now.ToUnixTimeMilliseconds(), when: When.NotExists);
        var next = sequence.StringIncrementAsync(SequenceKey);
        await sequence.ExecuteAsync();
        var score = await next;

        var indexKey = UserIndexKey(userId);
        await db.SortedSetAddAsync(indexKey, sessionId.ToString("D"), score);
        await db.KeyExpireAsync(indexKey, ttl);

        await TrimToCapAsync(indexKey, userId, opts.MaxPreviewSessionsPerUser);

        return dto;
    }

    public async Task<WidgetPreviewSessionDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var json = await db.StringGetAsync(SessionKey(sessionId));
        if (json.IsNullOrEmpty)
            return null;

        WidgetPreviewSessionDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<WidgetPreviewSessionDto>(((string)json)!, JsonOpts);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize widget preview session {SessionId}. Treating as missing.", sessionId);
            return null;
        }

        if (dto == null)
            return null;

        if (clock.UtcNow > dto.ExpiresUtc)
        {
            await EndAsync(sessionId, cancellationToken);
            return null;
        }

        return dto;
    }

    public async Task EndAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var json = await db.StringGetAsync(SessionKey(sessionId));
        await db.KeyDeleteAsync(SessionKey(sessionId));

        if (json.IsNullOrEmpty)
            return;

        try
        {
            var dto = JsonSerializer.Deserialize<WidgetPreviewSessionDto>(((string)json)!, JsonOpts);
            if (dto != null)
                await db.SortedSetRemoveAsync(UserIndexKey(dto.UserId), sessionId.ToString("D"));
        }
        catch (JsonException)
        {
        }
    }

    private async Task TrimToCapAsync(RedisKey indexKey, Guid userId, int maxPerUser)
    {
        var count = await db.SortedSetLengthAsync(indexKey);
        if (count <= maxPerUser)
            return;

        var overflow = (int)(count - maxPerUser);
        var oldest = await db.SortedSetRangeByRankAsync(indexKey, 0, overflow - 1);

        foreach (var member in oldest)
        {
            if (Guid.TryParse((string?)member, out var staleId))
                await db.KeyDeleteAsync(SessionKey(staleId));
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var evictedSessionId = (string?)member;
                LogOldestSessionEvicted(logger, evictedSessionId, userId);
            }
        }

        await db.SortedSetRemoveRangeByRankAsync(indexKey, 0, overflow - 1);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Evicted oldest preview session {SessionId} for user {UserId} due to MaxPreviewSessionsPerUser cap.")]
    private static partial void LogOldestSessionEvicted(ILogger logger, string? sessionId, Guid userId);
}
