using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery;

public sealed partial class SessionDiscoveryCandidateProvider : IWorkloadDiscoveryCandidateSink, IDiscoveryProvider
{
    private const int Capacity = 1000;

    private readonly DiscoveryCandidateEnvelopeValidator _validator;
    private readonly ILogger<SessionDiscoveryCandidateProvider> _logger;
    private readonly object _gate = new();
    private Dictionary<(string Type, string Identifier), DiscoveryCandidateEnvelope> _latest = new();
    private long _droppedCount;

    public SessionDiscoveryCandidateProvider(
        DiscoveryCandidateEnvelopeValidator validator,
        ILogger<SessionDiscoveryCandidateProvider> logger)
    {
        _validator = validator;
        _logger = logger;
    }

    public string ProviderType => "workload-session";

    public bool TryEnqueue(DiscoveryCandidateEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var (isValid, rejectionReason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);
        if (!isValid)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var type = LogValue.Safe(envelope.Type);
                var identifier = LogValue.Safe(envelope.Identifier);
                LogCandidateRejected(_logger, type, identifier, rejectionReason);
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

    public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
    {
        Dictionary<(string Type, string Identifier), DiscoveryCandidateEnvelope> drained;
        long dropped;
        lock (_gate)
        {
            drained = _latest;
            _latest = new();
            dropped = _droppedCount;
            _droppedCount = 0;
        }

        if (dropped > 0)
        {
            _logger.LogWarning(
                "Session discovery dropped {Count} candidate(s) since the last scan: {Capacity} distinct candidates were already waiting.",
                dropped, Capacity);
        }

        var results = drained.Values
            .Select(envelope => new DiscoveredCandidate(
                Type: envelope.Type,
                Identifier: envelope.Identifier,
                SuggestedPluginTypeId: null,
                Metadata: envelope.Metadata ?? new Dictionary<string, object?>()))
            .ToList();

        return Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(results.AsReadOnly());
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Session discovery candidate rejected: type={Type} identifier={Identifier} reason={Reason}")]
    private static partial void LogCandidateRejected(ILogger logger, string? type, string? identifier, string? reason);
}
