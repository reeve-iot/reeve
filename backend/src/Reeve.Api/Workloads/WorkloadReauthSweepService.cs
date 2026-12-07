using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Api.Workloads;

public sealed partial class WorkloadReauthSweepService(
    IServiceScopeFactory scopeFactory,
    IWorkloadSessionRegistry registry,
    ISystemClock clock,
    TimeProvider timeProvider,
    IOptions<WorkloadGatewayOptions> options,
    ILogger<WorkloadReauthSweepService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(60);

    private readonly IServiceScopeFactory scopeFactory = scopeFactory;
    private readonly IWorkloadSessionRegistry registry = registry;
    private readonly ISystemClock clock = clock;
    private readonly TimeProvider timeProvider = timeProvider;
    private readonly WorkloadGatewayOptions options = options.Value;
    private readonly ILogger<WorkloadReauthSweepService> logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(SweepInterval, timeProvider, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Workload reauth sweep iteration failed; will retry next interval.");
            }

            try
            {
                await Task.Delay(SweepInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SweepOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();

        var nearExpiry = await tokenService.GetNearExpiryAsync(clock.UtcNow, options.ReauthWindow, cancellationToken);
        if (nearExpiry.Count == 0)
        {
            return;
        }

        foreach (var token in nearExpiry)
        {
            var delivered = await registry.SendFrameAsync(
                token.InstanceId,
                SessionProtocol.CreateReauth(new ReauthFrame("token near expiry")),
                cancellationToken);
            if (delivered)
            {
                LogReauthNudgeSent(logger, token.InstanceId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent reauth nudge to workload instance {InstanceId} (token near expiry).")]
    private static partial void LogReauthNudgeSent(ILogger logger, Guid instanceId);
}
