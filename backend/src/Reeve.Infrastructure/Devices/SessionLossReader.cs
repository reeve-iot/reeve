using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Devices;

public sealed class SessionLossReader(IAdapterSessionPresence presence, ILogger<SessionLossReader> logger)
{
    public async Task<IReadOnlySet<Guid>> ReadLostAsync(IEnumerable<Guid> pluginInstanceIds, CancellationToken cancellationToken)
    {
        var distinct = pluginInstanceIds.Distinct().ToArray();
        if (distinct.Length == 0)
        {
            return new HashSet<Guid>();
        }

        try
        {
            var readings = await presence.ReadManyAsync(distinct, cancellationToken).ConfigureAwait(false);
            return readings.Where(pair => pair.Value == AdapterSessionReading.Absent).Select(pair => pair.Key).ToHashSet();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(exception, "The adapter sessions of {Count} plugin instance(s) could not be read; their devices keep their label.", distinct.Length);
            return new HashSet<Guid>();
        }
    }
}
