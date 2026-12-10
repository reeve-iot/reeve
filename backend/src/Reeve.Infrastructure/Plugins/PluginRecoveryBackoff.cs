using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginRecoveryBackoff
{
    internal static readonly TimeSpan Cap = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<Guid, FailedStart> failures = new();
    private readonly ConcurrentDictionary<Guid, string> reportedRefusals = new();
    private readonly ConcurrentDictionary<Guid, bool> noPoolReported = new();

    private sealed record FailedStart(int Attempts, DateTimeOffset RetryAtUtc, long? BuiltOnRevision);

    internal static TimeSpan DelayAfter(int failedAttempts, TimeSpan sweepInterval)
    {
        var intervals = Math.Pow(2, Math.Clamp(failedAttempts - 1, 0, 20)) - 1;
        return TimeSpan.FromTicks((long)Math.Min(sweepInterval.Ticks * intervals, Cap.Ticks));
    }

    public void RecordFailure(Guid instanceId, long? builtOnRevision, TimeSpan sweepInterval, DateTimeOffset now)
    {
        noPoolReported.TryRemove(instanceId, out _);
        failures.AddOrUpdate(instanceId,
            _ => new FailedStart(1, now + DelayAfter(1, sweepInterval), builtOnRevision),
            (_, current) => new FailedStart(current.Attempts + 1, now + DelayAfter(current.Attempts + 1, sweepInterval), builtOnRevision));
    }

    public bool IsRetryDue(Guid instanceId, DateTimeOffset now) =>
        !failures.TryGetValue(instanceId, out var failure) || failure.RetryAtUtc <= now;

    public void ResetIfBuiltBefore(Guid instanceId, long storedRevision)
    {
        if (failures.TryGetValue(instanceId, out var failure) && failure.BuiltOnRevision is { } builtOn && builtOn < storedRevision)
            Reset(instanceId);
    }

    public void Reset(Guid instanceId)
    {
        failures.TryRemove(instanceId, out _);
        reportedRefusals.TryRemove(instanceId, out _);
        noPoolReported.TryRemove(instanceId, out _);
    }

    public void ResetAll()
    {
        failures.Clear();
        foreach (var (instanceId, awayPool) in noPoolReported)
        {
            if (!awayPool)
                noPoolReported.TryRemove(instanceId, out _);
        }
    }

    public bool ReportNoPool(Guid instanceId, bool awayPool) => noPoolReported.TryAdd(instanceId, awayPool);

    public bool IsNoPoolReported(Guid instanceId) => noPoolReported.ContainsKey(instanceId);

    public DateTimeOffset? RetryAt(Guid instanceId) =>
        failures.TryGetValue(instanceId, out var failure) ? failure.RetryAtUtc : null;

    public bool IsNewRefusal(Guid instanceId, string refusal)
    {
        var previous = reportedRefusals.GetValueOrDefault(instanceId);
        reportedRefusals[instanceId] = refusal;
        return !string.Equals(previous, refusal, StringComparison.Ordinal);
    }
}
