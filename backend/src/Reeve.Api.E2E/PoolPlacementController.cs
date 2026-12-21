using System.Net;
using Microsoft.AspNetCore.Mvc;
using Orleans;
using Orleans.Runtime;
using Reeve.Api.Http;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.Api.E2E;

public sealed record SiloPlacement(string Address, string Ip);

public sealed record PoolPlacementResponse(IReadOnlyList<SiloPlacement> Instances, IReadOnlyList<SiloPlacement> Scopes);

[ApiController]
[Route("api/test/pools")]
[NoResponseCompression]
public sealed class PoolPlacementController(IPoolClientRoster roster) : ControllerBase
{
    [HttpGet("{poolId}/placement")]
    public async Task<ActionResult<PoolPlacementResponse>> Placement(
        string poolId, [FromQuery] Guid instanceId, [FromQuery] string pluginTypeId)
    {
        var pool = roster.Connected().FirstOrDefault(candidate => candidate.PoolId == poolId);
        if (pool is null)
        {
            return NotFound($"This replica holds no connection to the pool '{poolId}'.");
        }

        var instanceGrain = pool.Client.GetGrain<IPluginInstanceGrain>(instanceId).GetGrainId();
        var scopeType = pool.Client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(pluginTypeId, Guid.Empty)).GetGrainId().Type;
        var statistics = await pool.Client.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics();
        var instances = statistics
            .Where(statistic => statistic.GrainId == instanceGrain)
            .Select(statistic => Of(statistic.SiloAddress))
            .ToList();
        var scopes = statistics
            .Where(statistic => statistic.GrainId.Type == scopeType
                && ScopeKeys.Parse(statistic.GrainId.Key.ToString()!).PluginTypeId == pluginTypeId.ToLowerInvariant())
            .Select(statistic => Of(statistic.SiloAddress))
            .ToList();

        return new PoolPlacementResponse(instances, scopes);
    }

    private static SiloPlacement Of(SiloAddress silo)
    {
        IPAddress ip = silo.Endpoint.Address;
        return new SiloPlacement(silo.ToParsableString(), (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString());
    }
}
