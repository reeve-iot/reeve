using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;

namespace Reeve.Api.IntegrationTests.PoolCluster;

public sealed class PoolClusterHost(ReeveApiFactory factory) : IAsyncLifetime
{
    public WebApplicationFactory<Program> Roomy { get; private set; } = null!;

    public ValueTask InitializeAsync()
    {
        Roomy = PoolClusterRig.WithPermits(factory, PoolClusterRig.RoomyPermits);
        _ = Roomy.Services;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => Roomy.DisposeAsync();
}

internal sealed class PoolClusterRig(ReeveApiFactory factory, Func<WebApplicationFactory<Program>> hostOf)
{
    public PoolClusterRig(ReeveApiFactory factory, PoolClusterHost roomyHost)
        : this(factory, () => roomyHost.Roomy)
    {
    }

    internal const int RoomyPermits = 10_000;

    private static readonly IActivatorProvider Activators = new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<IActivatorProvider>();

    public WebApplicationFactory<Program> Host => hostOf();

    public string ClusterStoreConnectionString => factory.ClusterStoreConnectionString;

    public WebApplicationFactory<Program> WithPermits(int permits) => WithPermits(factory, permits);

    internal static WebApplicationFactory<Program> WithPermits(ReeveApiFactory factory, int permits, Action<IServiceCollection>? configure = null, bool reconcile = false) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", permits.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitWindowSeconds", "3600");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(PoolClientSettings.Default with
                {
                    RetryDelay = TimeSpan.FromMilliseconds(250),
                    MaxRetryDelay = TimeSpan.FromMilliseconds(250),
                    GatewayRefresh = TimeSpan.FromMilliseconds(250),
                });
                if (!reconcile)
                {
                    foreach (var descriptor in services.Where(descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && descriptor.ImplementationType == typeof(Reeve.Infrastructure.Plugins.Pools.Supervision.PoolInstanceReconciler)).ToList())
                    {
                        services.Remove(descriptor);
                    }
                }

                configure?.Invoke(services);
            });
        });

    public sealed record Pool(string Id, string Token, List<int> Exits, PoolBackendClient Backend)
    {
        public HttpMembershipTable Membership => new(Backend);

        public HttpGrainStorage Storage => new(Backend, new JsonStateSerializer(), Activators);
    }

    public async Task<Pool> DeployAsync()
    {
        var poolId = $"pool-{Guid.NewGuid():N}"[..20];
        using var scope = Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var (row, token) = DeployedPoolRows.New(scope.ServiceProvider, poolId, poolId);
        database.PluginPools.Add(row);
        await database.SaveChangesAsync();
        return ClientFor(poolId, token);
    }

    public Pool ClientFor(string poolId, string token)
    {
        var exits = new List<int>();
        var http = Host.CreateClient();
        return new Pool(poolId, token, exits, new PoolBackendClient(http, http.BaseAddress!, token, exits.Add));
    }

    public async Task<string> RotateTokenAsync(string poolId)
    {
        using var scope = Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await database.PluginPools.SingleAsync(pool => pool.Id == poolId);
        var token = PoolTokens.Generate();
        row.ReplaceTokenHash(token.Hash);
        await database.SaveChangesAsync();
        return token.Raw;
    }

    public async Task DeleteAsync(string poolId)
    {
        using var scope = Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        database.PluginPools.RemoveRange(await database.PluginPools.Where(pool => pool.Id == poolId).ToListAsync());
        await database.SaveChangesAsync();
    }

    public async Task<HttpResponseMessage> RawPostAsync(string route, string? token, string json = "{}", WebApplicationFactory<Program>? host = null)
    {
        using var http = (host ?? Host).CreateClient();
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
