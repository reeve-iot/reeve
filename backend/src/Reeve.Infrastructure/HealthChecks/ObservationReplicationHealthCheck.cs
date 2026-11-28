using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.HealthChecks;

public sealed class ObservationReplicationHealthCheck : IHealthCheck
{
    public static readonly TimeSpan IncompleteLimit = TimeSpan.FromMinutes(5);

    public const int StalledRounds = 10;

    public const int NamedInstances = 3;

    private readonly IObservationReplicationMode _replicationMode;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly ObservationShareProvider _shares;
    private readonly ObservationLocalSessions _owners;
    private readonly IObservationReaderHealth _readers;
    private readonly TimeProvider _time;

    internal ObservationReplicationHealthCheck(IObservationReplicationMode replicationMode,
        IOptions<WorkloadObservationReplicationOptions> options, ObservationShareProvider shares,
        ObservationLocalSessions owners, IObservationReaderHealth readers, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(replicationMode);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(shares);
        ArgumentNullException.ThrowIfNull(owners);
        ArgumentNullException.ThrowIfNull(readers);
        ArgumentNullException.ThrowIfNull(time);
        _replicationMode = replicationMode;
        _options = options.Value;
        _shares = shares;
        _owners = owners;
        _readers = readers;
        _time = time;
    }

    internal IObservationReplicationMode ReplicationMode => _replicationMode;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var source = _replicationMode.Source switch
        {
            ObservationReplicationSettingSource.Explicit => "explicit",
            ObservationReplicationSettingSource.Coordination => "from Coordination:Clustered",
            _ => "default, Coordination:Clustered unset",
        };
        var data = new Dictionary<string, object>
        {
            ["replicated"] = _replicationMode.Enabled,
            ["source"] = source,
        };
        if (!_replicationMode.Enabled)
            return Task.FromResult(new HealthCheckResult(HealthStatus.Healthy,
                $"Observation replication is disabled (source: {source}).", data: data));

        List<string> troubles = [];
        List<string> notes = [];
        Budget(troubles);
        PausedWriters(troubles);
        Readers(troubles, notes);

        return Task.FromResult(troubles.Count == 0
            ? new HealthCheckResult(HealthStatus.Healthy, string.Join(" ",
                [$"Observation replication is within its budget and every instance is current (source: {source}).", .. notes]), data: data)
            : new HealthCheckResult(HealthStatus.Degraded, string.Join(" ", [.. troubles, .. notes, $"(source: {source})."]), data: data));
    }

    private void Budget(List<string> troubles)
    {
        var report = _shares.Report;
        if (report.BelowMinimum)
            troubles.Add(
                Invariant($"The observation share is {report.ShareBytes} bytes across {report.Instances} instances, under ") +
                Invariant($"MinShareBytes ({report.MinShareBytes}); {Restore(report)}."));

        if (_options.TotalBudgetBytes is { } total && _options.RedisMaxmemoryBytes is { } maxmemory && total > maxmemory / 2)
            troubles.Add(
                Invariant($"TotalBudgetBytes ({total}) is above half of RedisMaxmemoryBytes ({maxmemory}); observation streams ") +
                "can crowd out the rest of Redis.");
    }

    private static string Restore(ObservationShareReport report)
    {
        var bytes = report.KnobBytesForMinShare;
        return report.Knob switch
        {
            ObservationMetrics.PerStreamBudgetKnob => Invariant($"raise PerStreamBudgetBytes to at least {bytes}"),
            ObservationMetrics.TotalBudgetKnob => Invariant($"set TotalBudgetBytes to at least {bytes}"),
            _ => Invariant($"raise Redis maxmemory and RedisMaxmemoryBytes to at least {bytes}"),
        };
    }

    private void PausedWriters(List<string> troubles)
    {
        var limit = TimeSpan.FromSeconds(_options.OomRetryMaxSeconds);
        var paused = _owners.Owners().Where(owner => owner.PausedFor > limit)
            .Select(owner => (owner.InstanceId, owner.WorkloadId)).ToList();
        if (paused.Count > 0)
            troubles.Add(
                Invariant($"Redis has refused observation writes as out of memory for longer than {limit.TotalSeconds:F0}s for ") +
                Invariant($"{Name(paused)}."));
    }

    private void Readers(List<string> troubles, List<string> notes)
    {
        var now = _time.GetUtcNow();
        var stale = _readers.Readers()
            .Where(reader => reader.IncompleteSince is { } since && now - since > IncompleteLimit)
            .Where(reader => !_owners.IsLive(reader.InstanceId)).ToList();
        var holed = stale.Where(reader => reader.Restorable).Select(reader => (reader.InstanceId, reader.WorkloadId)).ToList();
        if (holed.Count > 0)
            troubles.Add(
                Invariant($"This replica's observation view has been incomplete for longer than {IncompleteLimit.TotalMinutes:F0} ") +
                Invariant($"minutes for {Name(holed)}."));
        var unrestorable = stale.Where(reader => !reader.Restorable).Select(reader => (reader.InstanceId, reader.WorkloadId))
            .ToList();
        if (unrestorable.Count > 0)
            notes.Add(Invariant($"The plugin cannot restore a checkpoint, so this replica's view stays incomplete for ") +
                      Invariant($"{Name(unrestorable)}."));

        var stalledAfter = StalledAfter(_options);
        if (_readers.LastSuccessfulRoundAt is { } last && now - last > stalledAfter)
            troubles.Add(
                Invariant($"The observation poll loop has not finished a round successfully for {(now - last).TotalSeconds:F0}s ") +
                Invariant($"(threshold: {stalledAfter.TotalSeconds:F1}s)."));
    }

    internal static TimeSpan StalledAfter(WorkloadObservationReplicationOptions options)
    {
        var interval = options.EffectiveReaderMode == ObservationReaderMode.Polling
            ? options.PollInterval
            : options.IdlePollInterval;
        var rounds = interval * StalledRounds;
        var backoffs = ObservationReaderSchedule.MaxBackoff * 2;
        return rounds > backoffs ? rounds : backoffs;
    }

    private static string Name(List<(Guid InstanceId, string WorkloadId)> instances)
    {
        var named = string.Join(", ", instances.Take(NamedInstances).Select(i => $"{i.InstanceId} ({i.WorkloadId})"));
        return instances.Count > NamedInstances ? $"{named} and {instances.Count - NamedInstances} more" : named;
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
