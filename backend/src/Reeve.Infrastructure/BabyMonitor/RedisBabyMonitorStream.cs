using System.Globalization;
using Reeve.Application.BabyMonitor.Evaluation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class RedisBabyMonitorStream(IConnectionMultiplexer redis) : IBabyMonitorStream
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(15);
    public async Task<IReadOnlyList<BabyMonitorStreamEntry>> ReadAfterAsync(Guid profileId, string cursor, int count, CancellationToken ct)
    {
        var rows = await redis.GetDatabase().StreamRangeAsync(BabyMonitorRedisKeys.Stream(profileId), "(" + cursor, "+", count).WaitAsync(ct);
        return rows.Select(Decode).ToArray();
    }
    public Task AppendSoundAsync(IReadOnlyCollection<Guid> profileIds, Guid cameraDeviceId, string soundClass, double? confidence, CancellationToken ct)
        => AppendMany(profileIds.Select(id => (id, new NameValueEntry[] { new("t", "sound"), new("cam", cameraDeviceId.ToString("N")), new("cls", soundClass.Trim()), new("conf", confidence?.ToString("R", CultureInfo.InvariantCulture) ?? "") })), ct);
    public Task AppendAcknowledgeAsync(Guid profileId, Guid episodeId, Guid userId, CancellationToken ct) => Append(profileId, [new("t","ack"),new("ep",episodeId.ToString("N")),new("uid",userId.ToString("N"))], ct);
    public Task AppendTestAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct) => Append(profileId, [new("t","test"),new("sid",sessionId.ToString("N")),new("uid",userId.ToString("N"))], ct);
    public Task AppendSessionStartedAsync(Guid profileId, Guid sessionId, Guid userId, CancellationToken ct) => Append(profileId, [new("t","session"),new("sid",sessionId.ToString("N")),new("uid",userId.ToString("N"))], ct);
    private Task Append(Guid id, NameValueEntry[] fields, CancellationToken ct) => AppendMany([(id, fields)], ct);
    private async Task AppendMany(IEnumerable<(Guid Id, NameValueEntry[] Fields)> values, CancellationToken ct)
    {
        foreach (var (id, fields) in values)
        {
            var db = redis.GetDatabase(); var tx = db.CreateTransaction();
            _ = tx.StreamAddAsync(BabyMonitorRedisKeys.Stream(id), fields, null, 1000, true);
            _ = tx.KeyExpireAsync(BabyMonitorRedisKeys.Stream(id), Ttl); await tx.ExecuteAsync().WaitAsync(ct);
        }
    }
    private static BabyMonitorStreamEntry Decode(StreamEntry row)
    {
        var id = row.Id.ToString(); var ms = long.TryParse(id.Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(ms); var f = row.Values.ToDictionary(x => x.Name.ToString(), x => x.Value.ToString());
        bool TryGuid(string key, out Guid result) => Guid.TryParseExact(f.GetValueOrDefault(key), "N", out result);
        switch (f.GetValueOrDefault("t"))
        {
            case "sound" when TryGuid("cam", out var camera): return new BabyMonitorSoundEntry(id, at, camera, f.GetValueOrDefault("cls") ?? "", double.TryParse(f.GetValueOrDefault("conf"), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : null);
            case "ack" when TryGuid("ep", out var ep) && TryGuid("uid", out var uid): return new BabyMonitorAcknowledgeEntry(id, at, ep, uid);
            case "test" when TryGuid("sid", out var sid) && TryGuid("uid", out var tuid): return new BabyMonitorTestEntry(id, at, sid, tuid);
            case "session" when TryGuid("sid", out var ssid) && TryGuid("uid", out var suid): return new BabyMonitorSessionStartedEntry(id, at, ssid, suid);
            default: return new BabyMonitorUnknownEntry(id, at);
        }
    }
}
