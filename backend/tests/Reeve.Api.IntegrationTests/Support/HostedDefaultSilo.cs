using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol;

namespace Reeve.Api.IntegrationTests;

internal sealed class HostedDefaultSilo : IAsyncDisposable
{
    private static readonly TimeSpan Admission = TimeSpan.FromSeconds(60);

    private readonly PoolSilo silo;
    private readonly string filesRoot;

    private HostedDefaultSilo(PoolSilo silo, string filesRoot)
    {
        this.silo = silo;
        this.filesRoot = filesRoot;
    }

    public static Task<HostedDefaultSilo> StartAsync(ReeveApiFactory factory, WebApplicationFactory<Program> backend) =>
        StartAsync(backend, () => factory.AwaitAppliedAsync(backend.Services));

    public static async Task<HostedDefaultSilo> StartAsync(WebApplicationFactory<Program> backend, Func<Task> awaitApplied)
    {
        var token = await SetTokenAsync(backend);
        await awaitApplied();
        var http = backend.CreateClient();
        var backendClient = new PoolBackendClient(http, http.BaseAddress!, token.Raw, _ => { });
        var identity = await PoolCertificateFetch.FetchAsync(backendClient, CancellationToken.None).WaitAsync(Admission);
        var (siloPort, gatewayPort) = FreePortPair();
        var filesRoot = Path.Combine(Path.GetTempPath(), "reeve-default-silo-" + Guid.NewGuid().ToString("N"));
        var files = PoolFileDirectory.Resolve(PoolSeeding.DefaultPoolId, filesRoot);
        files.Prepare();
        var plan = new PoolSiloPlan(
            identity, backendClient, new PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null),
            new PoolAdvertisementChoice.Advertised(IPAddress.Loopback, siloPort, gatewayPort), PoolBuild.Current, files);
        var silo = await PoolSilo.StartAsync(plan, new SilentLogs(), CancellationToken.None).WaitAsync(Admission);
        var started = new HostedDefaultSilo(silo, filesRoot);
        try
        {
            await WhenConnectedAsync(backend.Services.GetRequiredService<IPoolClientRoster>());
            return started;
        }
        catch
        {
            await started.DisposeAsync();
            throw;
        }
    }

    public static async Task<GeneratedPoolToken> SetTokenAsync(WebApplicationFactory<Program> backend)
    {
        var token = PoolTokens.Generate();
        using var scope = backend.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginPools.SingleAsync(pool => pool.Id == PoolSeeding.DefaultPoolId);
        row.ReplaceTokenHash(token.Hash);
        await db.SaveChangesAsync();
        return token;
    }

    public async ValueTask DisposeAsync()
    {
        await silo.DisposeAsync();
        try { Directory.Delete(filesRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task WhenConnectedAsync(IPoolClientRoster roster)
    {
        using var limit = new CancellationTokenSource(Admission);
        while (!roster.Connected().Any(pool => pool.PoolId == PoolSeeding.DefaultPoolId))
        {
            await roster.NextConnectionAsync(limit.Token);
        }
    }

    internal static (int Silo, int Gateway) FreePortPair()
    {
        using var first = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }

    private sealed class SilentLogs : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
