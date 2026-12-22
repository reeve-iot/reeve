using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

internal sealed class SiloGateway(IServiceProvider silo) : IHostedService, IAsyncDisposable
{
    private readonly ConcurrentDictionary<ConnectionContext, bool> connections = new();
    private WebApplication? app;

    public Uri AddressFor(Guid workloadId) =>
        new UriBuilder(app!.Urls.Single()) { Scheme = Uri.UriSchemeWs, Path = WorkloadGatewayRoute.PathPrefix + workloadId }.Uri;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Use(next => connection => TrackAsync(next, connection))));
        builder.Services.AddRoutingCore();
        builder.Services.AddSingleton<IHostLifetime, BackendSiloHostLifetime>();
        Share<ILoggerFactory>(builder.Services);
        Share<TimeProvider>(builder.Services);
        Share<ISystemClock>(builder.Services);
        Share<IOptions<WorkloadGatewayOptions>>(builder.Services);
        Share<IWorkloadHandshakeRateLimiter>(builder.Services);
        Share<IWorkloadTokenService>(builder.Services);
        Share<IWorkloadSessionRegistry>(builder.Services);
        Share<IWorkloadSessionSink>(builder.Services);
        app = builder.Build();
        app.UseWebSockets();
        app.MapWorkloadGateway();
        await app.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            foreach (var connection in connections.Keys)
            {
                connection.Abort();
            }
        }

        await app!.StopAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => app?.DisposeAsync() ?? ValueTask.CompletedTask;

    private void Share<TService>(IServiceCollection services)
        where TService : class => services.AddSingleton(silo.GetRequiredService<TService>());

    private async Task TrackAsync(ConnectionDelegate next, ConnectionContext connection)
    {
        connections[connection] = true;
        try
        {
            await next(connection);
        }
        finally
        {
            connections.TryRemove(connection, out _);
        }
    }
}
