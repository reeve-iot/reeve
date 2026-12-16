using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneLocation(
    IServiceScopeFactory scopes,
    IMediaPlaneCredentials credentials,
    IOptions<CameraMediaPlaneOptions> options,
    ILogger<MediaPlaneLocation> logger) : IMediaPlaneSettings
{
    private MediaPlaneSettings current = MediaPlaneSettings.From(options.Value, null);

    public MediaPlaneSettings Current => Volatile.Read(ref current);

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var endpoint = await LocateAsync(cancellationToken).ConfigureAwait(false);
        var next = MediaPlaneSettings.From(options.Value, endpoint);
        var previous = Interlocked.Exchange(ref current, next);
        if (previous.ControlAddress != next.ControlAddress)
        {
            LogLocated(logger, next.ControlAddress?.Host ?? "nowhere");
        }
    }

    private async Task<MediaPlaneEndpoint?> LocateAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var application = await db.WorkloadApplications.AsNoTracking()
            .Where(candidate => candidate.TypeId == MediaPlaneApplication.TypeId)
            .Select(candidate => new { candidate.Id, candidate.IsEnabled })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (application is not { IsEnabled: true })
        {
            return null;
        }

        var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .GetByWorkloadAsync(application.Id, MediaPlaneApplication.WorkloadId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.State == WorkloadInstanceState.Terminating)
        {
            return null;
        }

        if (await credentials.ReadAsync(cancellationToken).ConfigureAwait(false) is not { } secrets)
        {
            return null;
        }

        var host = await HostAsync(scope.ServiceProvider, row, cancellationToken).ConfigureAwait(false);
        var parameters = row.GetResolvedParameters();
        return new MediaPlaneEndpoint(
            Address(host, MediaPlaneApplication.ControlPort),
            Address(host, MediaPlaneApplication.SignallingPort),
            Address(host, MediaPlaneApplication.RemuxPort),
            MediaPlaneApplication.RtspAddress,
            MediaPlaneApplication.Username,
            secrets.Password,
            secrets.IngestSecret,
            ReadTimeout(parameters.GetValueOrDefault(MediaPlaneApplication.ReadTimeoutParameter)),
            Encoder(parameters.GetValueOrDefault(MediaPlaneApplication.EncoderParameter)));
    }

    private static async Task<string> HostAsync(
        IServiceProvider services, WorkloadInstance row, CancellationToken cancellationToken)
    {
        var name = DefaultWorkloadResourceNamer.Instance.ObjectName(
            new WorkloadNamingSubject { GroupId = row.GroupId, WorkloadId = row.WorkloadId, Inst8 = row.Inst8 });
        if (row.Provider != KubernetesProvider.Id)
        {
            return name;
        }

        var settings = await services.GetRequiredService<IWorkloadGatewaySettingsReader>()
            .ReadAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(settings.KubernetesNamespace) ? name : $"{name}.{settings.KubernetesNamespace}.svc";
    }

    private static Uri Address(string host, int port) => new($"http://{host}:{port.ToString(CultureInfo.InvariantCulture)}/");

    private static TimeSpan ReadTimeout(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : MediaPlaneSettings.DefaultReadTimeout;

    private static string? Encoder(string? value) =>
        string.IsNullOrEmpty(value) || string.Equals(value, "none", StringComparison.Ordinal) ? null : value;

    [LoggerMessage(Level = LogLevel.Information, Message = "The media plane is now reached at {Host}.")]
    private static partial void LogLocated(ILogger logger, string host);
}

public sealed partial class MediaPlaneLocationRefresher(
    MediaPlaneLocation location, TimeProvider clock, ILogger<MediaPlaneLocationRefresher> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await location.RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception failure)
            {
                LogRefreshFailed(logger, failure);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reeve could not look up the deployed media plane; it keeps the last location it knew.")]
    private static partial void LogRefreshFailed(ILogger logger, Exception failure);
}
