using System.Text.Json;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;
using CandidateDto = Reeve.PluginAbstractions.Discovery.DiscoveredCandidate;

namespace Reeve.Infrastructure.Discovery;

public sealed class DiscoveryCandidateWriter(PluginRegistry pluginRegistry, IBackendCluster cluster)
{
    public async Task<int> WriteAsync(IEnumerable<CandidateDto> candidates, CancellationToken cancellationToken)
    {
        var devices = new Dictionary<(string Type, string Identifier), CandidateDto>();
        foreach (var candidate in candidates)
        {
            devices[(candidate.Type, candidate.Identifier)] = candidate;
        }

        var matcherIndex = pluginRegistry.MatcherIndex;
        var sightings = devices.Values
            .Select(candidate => new DeviceSighting(
                candidate.Type,
                candidate.Identifier,
                matcherIndex.Match(candidate) ?? candidate.SuggestedPluginTypeId,
                SerializeMetadata(candidate.Metadata)))
            .ToArray();
        var outcome = await cluster.Grains.GetGrain<IDiscoveryCandidatesGrain>(0).SeenAsync(sightings)
            .WaitAsync(cancellationToken).ConfigureAwait(false);

        if (outcome.NotSaved > 0 && outcome.NotSaved == devices.Count)
        {
            throw new InvalidOperationException(
                $"None of the {devices.Count} discovered device(s) could be saved: {outcome.FirstFailure}");
        }

        return devices.Count;
    }

    internal static string SerializeMetadata(IReadOnlyDictionary<string, object?> metadata)
    {
        var safe = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (key is "host" or "port" or "addresses" or "instanceName" or "serviceType"
                or "address" or "st" or "server" or "location"
                or "vendor" or "product" or "serial" or "manufacturer" or "productName" or "devPath"
                or "rssi" or "name" or "manufacturerData" or "serviceUUIDs"
                or "vendorClassIdentifier" or "hostname" or "parameterRequestList" or "messageType"
                or "mac" or "ip" or "connectionType" or "oui")
            {
                safe[key] = value;
            }
        }
        return JsonSerializer.Serialize(safe);
    }
}
