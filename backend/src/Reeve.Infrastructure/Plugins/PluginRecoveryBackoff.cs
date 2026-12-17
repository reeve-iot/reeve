using System.Collections.Concurrent;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginRecoveryBackoff
{
    internal static readonly TimeSpan Cap = StartBackoff.Cap;

    private readonly ConcurrentDictionary<Guid, FailedStart> failures = new();
    private readonly ConcurrentDictionary<Guid, string> reportedRefusals = new();
    private readonly ConcurrentDictionary<Guid, byte> noPoolReported = new();

    private sealed record FailedStart(int Attempts, DateTimeOffset RetryAtUtc, long? BuiltOnRevision);

    internal static TimeSpan DelayAfter(int failedAttempts, TimeSpan sweepInterval) =>
        StartBackoff.DelayAfter(failedAttempts, sweepInterval);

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
    }

    public bool ReportNoPool(Guid instanceId) => noPoolReported.TryAdd(instanceId, 0);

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
