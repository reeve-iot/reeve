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

public sealed record PoolPlacementResponse(SiloPlacement? Instance, IReadOnlyList<SiloPlacement> Scopes);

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

        var management = pool.Client.GetGrain<IManagementGrain>(0);
        var instance = await management.GetActivationAddress(pool.Client.GetGrain<IPluginInstanceGrain>(instanceId));
        var scopeType = pool.Client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(pluginTypeId, Guid.Empty)).GetGrainId().Type;
        var scopes = (await management.GetDetailedGrainStatistics())
            .Where(statistic => statistic.GrainId.Type == scopeType
                && ScopeKeys.Parse(statistic.GrainId.Key.ToString()!).PluginTypeId == pluginTypeId.ToLowerInvariant())
            .Select(statistic => Of(statistic.SiloAddress))
            .ToList();

        return new PoolPlacementResponse(instance is null ? null : Of(instance), scopes);
    }

    private static SiloPlacement Of(SiloAddress silo)
    {
        IPAddress ip = silo.Endpoint.Address;
        return new SiloPlacement(silo.ToParsableString(), (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString());
    }
}
