using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

internal sealed partial class OrleansPoolClient : IPoolClient
{
    private readonly string poolId;
    private readonly IHost host;
    private readonly PoolClientView view;
    private readonly IReadOnlyList<X509Certificate2> certificates;
    private readonly IClusterClient client;
    private readonly TimeSpan stopBudget;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();
    private Task starting = Task.CompletedTask;

    public OrleansPoolClient(string poolId, IHost host, PoolClientView view, IReadOnlyList<X509Certificate2> certificates, DateTimeOffset certificateNotAfter, TimeSpan stopBudget, ILogger logger)
    {
        this.poolId = poolId;
        this.host = host;
        client = host.Services.GetRequiredService<IClusterClient>();
        CertificateNotAfter = certificateNotAfter;
        this.view = view;
        this.certificates = certificates;
        this.stopBudget = stopBudget;
        this.logger = logger;
    }

    public IClusterClient Client => client;

    public DateTimeOffset CertificateNotAfter { get; }

    public PoolClientStatus Status => view.Status;

    public void Start() => starting = Task.Run(ConnectAsync);

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await starting.ConfigureAwait(false);
        try
        {
            using var budget = new CancellationTokenSource(stopBudget);
            await host.StopAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, poolId, exception.Message);
        }
        finally
        {
            host.Dispose();
            stopping.Dispose();
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    private async Task ConnectAsync()
    {
        try
        {
            await host.StartAsync(stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogStartFailed(logger, poolId, exception.Message);
            view.SetLink(new PoolLink.Ended(exception.Message));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} did not stop cleanly: {Reason}")]
    private static partial void LogStopFailed(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} ended without connecting: {Reason}")]
    private static partial void LogStartFailed(ILogger logger, string poolId, string reason);
}
