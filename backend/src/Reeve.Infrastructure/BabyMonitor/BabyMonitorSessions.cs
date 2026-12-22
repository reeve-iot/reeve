namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorSessions(TimeSpan lifetime, int limit)
{
    private sealed record Entry(BabyMonitorSession Session, DateTimeOffset ExpiresAt, DateTimeOffset? TestedAt);

    private readonly Dictionary<Guid, Entry> entries = [];

    public BabyMonitorSession[] Live(DateTimeOffset now) => [.. entries.Values.Where(entry => entry.ExpiresAt > now).Select(entry => entry.Session)];

    public bool AnyLive(DateTimeOffset now) => entries.Values.Any(entry => entry.ExpiresAt > now);

    public Guid? Start(Guid userId, string installationId, DateTimeOffset now)
    {
        foreach (var gone in entries.Values
            .Where(entry => entry.ExpiresAt <= now || (entry.Session.UserId == userId && entry.Session.InstallationId == installationId))
            .Select(entry => entry.Session.SessionId).ToArray())
        {
            entries.Remove(gone);
        }

        if (entries.Count >= limit)
        {
            return null;
        }

        var session = new BabyMonitorSession { SessionId = Guid.NewGuid(), UserId = userId, InstallationId = installationId };
        entries[session.SessionId] = new Entry(session, now + lifetime, null);
        return session.SessionId;
    }

    public bool Renew(Guid sessionId, Guid userId, DateTimeOffset now)
    {
        if (Find(sessionId, now) is not { } entry || entry.Session.UserId != userId)
        {
            return false;
        }

        entries[sessionId] = entry with { ExpiresAt = now + lifetime };
        return true;
    }

    public BabyMonitorSessionEnd End(Guid sessionId, Guid userId, DateTimeOffset now)
    {
        if (Find(sessionId, now) is not { } entry)
        {
            return BabyMonitorSessionEnd.Missing;
        }

        if (entry.Session.UserId != userId)
        {
            return BabyMonitorSessionEnd.NotYours;
        }

        entries.Remove(sessionId);
        return BabyMonitorSessionEnd.Ended;
    }

    public BabyMonitorTestAlert Test(Guid sessionId, Guid userId, TimeSpan cooldown, DateTimeOffset now)
    {
        if (Find(sessionId, now) is not { } entry || entry.Session.UserId != userId)
        {
            return BabyMonitorTestAlert.SessionUnknown;
        }

        if (entry.TestedAt is { } tested && now - tested < cooldown)
        {
            return BabyMonitorTestAlert.TooSoon;
        }

        entries[sessionId] = entry with { TestedAt = now };
        return BabyMonitorTestAlert.Sent;
    }

    private Entry? Find(Guid sessionId, DateTimeOffset now) =>
        entries.TryGetValue(sessionId, out var entry) && entry.ExpiresAt > now ? entry : null;
}
