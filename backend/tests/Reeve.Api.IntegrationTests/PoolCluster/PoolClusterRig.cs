using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;

namespace Reeve.Api.IntegrationTests.PoolCluster;

internal sealed class PoolClusterRig(ReeveApiFactory factory)
{
    private static readonly IActivatorProvider Activators = new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<IActivatorProvider>();

    public sealed record Pool(string Id, string Token, List<int> Exits, PoolBackendClient Backend)
    {
        public HttpMembershipTable Membership => new(Backend);

        public HttpGrainStorage Storage => new(Backend, new JsonStateSerializer(), Activators);
    }

    public async Task<Pool> DeployAsync()
    {
        var poolId = PoolDial.NewPoolId();
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (row, token) = DeployedPoolRows.New(scope.ServiceProvider, poolId, poolId);
        database.PluginPools.Add(row);
        await database.SaveChangesAsync();
        return ClientFor(poolId, token);
    }

    public Pool ClientFor(string poolId, string token)
    {
        var exits = new List<int>();
        var http = factory.CreateClient();
        return new Pool(poolId, token, exits, new PoolBackendClient(http, http.BaseAddress!, token, exits.Add));
    }

    public async Task RotateTokenAsync(string poolId)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await database.PluginPools.SingleAsync(pool => pool.Id == poolId);
        row.ReplaceTokenHash(PoolTokens.Generate().Hash);
        await database.SaveChangesAsync();
    }

    public async Task DeleteAsync(string poolId)
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        database.PluginPools.RemoveRange(await database.PluginPools.Where(pool => pool.Id == poolId).ToListAsync());
        await database.SaveChangesAsync();
    }

    public async Task<HttpResponseMessage> RawPostAsync(string route, string? token, string json = "{}")
    {
        using var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request);
    }

    private sealed class JsonStateSerializer : IGrainStorageSerializer
    {
        public BinaryData Serialize<T>(T? input) => BinaryData.FromObjectAsJson(input);

        public T Deserialize<T>(BinaryData input) => input.ToObjectFromJson<T>()!;
    }
}

public sealed class SampleState
{
    public string Text { get; set; } = string.Empty;
}
