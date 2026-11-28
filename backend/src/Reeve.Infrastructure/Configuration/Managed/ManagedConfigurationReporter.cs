using System.Collections.Concurrent;
using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public interface IManagedConfigurationReporter
{
    void Invalid(string feature, string reason);

    void Valid(string feature);
}

public sealed class ManagedConfigurationReporter(TimeProvider time) : IManagedConfigurationReporter, IManagedConfigurationErrors
{
    private readonly ConcurrentDictionary<string, ManagedConfigurationError> open = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ManagedConfigurationError> awaitingRestart = new(StringComparer.Ordinal);

    public IReadOnlyList<ManagedConfigurationError> Open => open.Values.OrderBy(error => error.Feature, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<ManagedConfigurationError> AwaitingRestart =>
        awaitingRestart.Values.OrderBy(error => error.Feature, StringComparer.Ordinal).ToArray();

    public bool RestartNeeded(string feature, string reason)
    {
        if (awaitingRestart.TryGetValue(feature, out var existing) && string.Equals(existing.Reason, reason, StringComparison.Ordinal)) return false;
        awaitingRestart[feature] = new ManagedConfigurationError(feature, reason, time.GetUtcNow());
        return true;
    }

    public bool RestartNotNeeded(string feature) => awaitingRestart.TryRemove(feature, out _);

    public void Invalid(string feature, string reason)
    {
        if (open.TryGetValue(feature, out var existing) && string.Equals(existing.Reason, reason, StringComparison.Ordinal)) return;
        open[feature] = new ManagedConfigurationError(feature, reason, time.GetUtcNow());
    }

    public void Valid(string feature) => open.TryRemove(feature, out _);
}
