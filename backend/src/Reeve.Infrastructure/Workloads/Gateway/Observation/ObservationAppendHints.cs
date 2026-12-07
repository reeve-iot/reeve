using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public sealed record ObservationAppendedHint(Guid InstanceId);

internal interface IObservationAppendHints
{
    void Appended(Guid instanceId, string workloadId);
}

internal sealed class NoObservationAppendHints : IObservationAppendHints
{
    public static readonly NoObservationAppendHints Instance = new();

    public void Appended(Guid instanceId, string workloadId)
    {
    }
}

internal sealed partial class ObservationAppendHints : IObservationAppendHints
{
    private readonly IClusterBus _bus;
    private readonly bool _publishes;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger<ObservationAppendHints> _logger;

    public ObservationAppendHints(IClusterBus bus, IOptions<WorkloadObservationReplicationOptions> options,
        ObservationMetrics metrics, ILogger<ObservationAppendHints> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _bus = bus;
        _publishes = options.Value.EffectiveReaderMode != ObservationReaderMode.Polling;
        _metrics = metrics;
        _logger = logger;
    }

    public void Appended(Guid instanceId, string workloadId)
    {
        if (_publishes) _ = PublishAsync(instanceId, workloadId);
    }

    private async Task PublishAsync(Guid instanceId, string workloadId)
    {
        try
        {
            await _bus.PublishAsync(ClusterChannels.ObservationAppended, new ObservationAppendedHint(instanceId))
                .ConfigureAwait(false);
            _metrics.HintPublished(workloadId);
        }
        catch (Exception ex)
        {
            LogHintPublishFailed(_logger, ex, instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Publishing the observation hint of workload instance {InstanceId} failed; readers read its entries on their next full round.")]
    private static partial void LogHintPublishFailed(ILogger logger, Exception exception, Guid instanceId);
}
