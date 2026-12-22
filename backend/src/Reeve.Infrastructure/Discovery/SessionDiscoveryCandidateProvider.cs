using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery;

public sealed partial class SessionDiscoveryCandidateProvider(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<SessionDiscoveryCandidateProvider> logger) : BackgroundService, IWorkloadDiscoveryCandidateSink
{
    internal static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(30);

    private const int Capacity = 1000;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Type, string Identifier), DiscoveryCandidateEnvelope> _latest = new();
    private long _droppedCount;

    public bool TryEnqueue(DiscoveryCandidateEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var (isValid, rejectionReason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);
        if (!isValid)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var type = LogValue.Safe(envelope.Type);
                var identifier = LogValue.Safe(envelope.Identifier);
                LogCandidateRejected(logger, type, identifier, rejectionReason);
            }
            return false;
        }

        var key = (envelope.Type, envelope.Identifier);
        lock (_gate)
        {
            if (_latest.Count >= Capacity && !_latest.ContainsKey(key))
            {
                _droppedCount++;
                return false;
            }

            _latest[key] = envelope;
            return true;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await WriteWaitingAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(WriteInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await WriteWaitingAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task WriteWaitingAsync(CancellationToken cancellationToken)
    {
        List<DiscoveryCandidateEnvelope> waiting;
        long dropped;
        lock (_gate)
        {
            waiting = [.. _latest.Values];
            dropped = _droppedCount;
            _droppedCount = 0;
        }

        if (dropped > 0)
        {
            LogDropped(logger, dropped, Capacity);
        }

        if (waiting.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DiscoveryCandidateWriter>()
                .WriteAsync(waiting.Select(ToCandidate), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            LogNotWritten(logger, failure, waiting.Count);
            return;
        }

        Forget(waiting);
    }

    private void Forget(List<DiscoveryCandidateEnvelope> written)
    {
        lock (_gate)
        {
            foreach (var envelope in written)
            {
                var key = (envelope.Type, envelope.Identifier);
                if (ReferenceEquals(_latest.GetValueOrDefault(key), envelope))
                {
                    _latest.Remove(key);
                }
            }
        }
    }

    private static DiscoveredCandidate ToCandidate(DiscoveryCandidateEnvelope envelope) => new(
        Type: envelope.Type,
        Identifier: envelope.Identifier,
        SuggestedPluginTypeId: null,
        Metadata: envelope.Metadata ?? new Dictionary<string, object?>());

    [LoggerMessage(Level = LogLevel.Debug, Message = "Session discovery candidate rejected: type={Type} identifier={Identifier} reason={Reason}")]
    private static partial void LogCandidateRejected(ILogger logger, string? type, string? identifier, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session discovery dropped {Count} candidate(s) since the last write: {Capacity} distinct candidates were already waiting.")]
    private static partial void LogDropped(ILogger logger, long count, int capacity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} session discovery candidate(s) were not written; the next write tries again.")]
    private static partial void LogNotWritten(ILogger logger, Exception failure, int count);
}
