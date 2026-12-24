using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.ClusterHost;

internal sealed class ReplicaHost : IAsyncDisposable
{
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    private readonly WebApplicationFactory<Program> host;
    private readonly string replicaId;

    private ReplicaHost(WebApplicationFactory<Program> host, string replicaId)
    {
        this.host = host;
        this.replicaId = replicaId;
        Client = host.CreateClient();
    }

    public HttpClient Client { get; }

    public HttpClient CreateUnboundedClient()
    {
        var client = host.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    public string ReplicaId => replicaId;

    public IServiceProvider Services => host.Services;

    public TestServer Server => host.Server;

    public static Task<ReplicaHost> StartServingAsync(
        ReeveApiFactory factory, Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string>? settings = null, string name = "replica", string? replicaId = null)
    {
        replicaId ??= $"{name}-{Guid.NewGuid():N}";
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workflow:Engine:ReplicaId", replicaId);
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }

            if (configureServices is not null)
            {
                builder.ConfigureServices(configureServices);
            }
        });
        return Task.FromResult(new ReplicaHost(host, replicaId));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await host.DisposeAsync();
    }
}
