using Microsoft.EntityFrameworkCore;
using Reeve.Api.Realtime;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.Hubs;

public interface IAdminPermissionLookup
{
    Task<IReadOnlySet<string>> GetHeldCodesAsync(Guid userId, CancellationToken cancellationToken);

    Task<bool> IsTokenLiveAsync(Guid tokenId, CancellationToken cancellationToken);
}

public sealed class DatabaseAdminPermissionLookup(ReeveDbContext db, TimeProvider timeProvider) : IAdminPermissionLookup
{
    public async Task<bool> IsTokenLiveAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await db.PersonalAccessTokens.AsNoTracking().AnyAsync(
            token => token.Id == tokenId && token.RevokedAtUtc == null && (token.ExpiresAtUtc == null || token.ExpiresAtUtc > now), cancellationToken);
    }

    public async Task<IReadOnlySet<string>> GetHeldCodesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var codes = AlertAccess.RealtimePermissionCodes.ToList();
        var held = await db.Users.AsNoTracking().Where(user => user.Id == userId && user.Status == UserStatus.Active)
            .SelectMany(user => user.UserRoles).SelectMany(userRole => userRole.Role.RolePermissions)
            .Select(rolePermission => rolePermission.Permission.Code).Where(code => codes.Contains(code)).Distinct()
            .ToListAsync(cancellationToken);
        return held.ToHashSet(StringComparer.Ordinal);
    }
}

public sealed class AdminPermissionRevalidationService(
    AdminConnectionRegistry registry,
    IServiceScopeFactory scopeFactory,
    ILogger<AdminPermissionRevalidationService> logger,
    TimeProvider timeProvider,
    IOptions<AdminPermissionRevalidationOptions> options,
    IAdminPermissionRecheckNotifier localNotifier) : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);
    private CancellationToken stopping;
    private readonly object recheckSync = new();
    private bool recheckRunning;
    private bool pendingRecheck;
    private int outage;
    private TimeSpan Interval => options.Value.Interval;
    private TimeSpan Grace => options.Value.RecheckGrace;

    internal Action? PassCompleted { get; set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        stopping = stoppingToken;
        localNotifier.Requested += OnLocalRequest;
        try
        {
            using var timer = new PeriodicTimer(Interval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken)) await RecheckAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void OnLocalRequest() => _ = RecheckLocallyAsync();

    private async Task RecheckLocallyAsync()
    {
        try { await RecheckAsync(stopping); }
        catch (OperationCanceledException) { }
    }

    public async Task RecheckAsync(CancellationToken cancellationToken)
    {
        lock (recheckSync)
        {
            if (recheckRunning) { pendingRecheck = true; return; }
            recheckRunning = true;
        }
        try
        {
            while (true)
            {
                try
                {
                    var failed = 0;
                    await registry.RecheckAsync(async (userId, token) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        return await scope.ServiceProvider.GetRequiredService<IAdminPermissionLookup>()
                            .GetHeldCodesAsync(userId, token);
                    }, timeProvider.GetUtcNow, Grace, options.Value.CheckTimeout, timeProvider, cancellationToken, _ => Interlocked.Exchange(ref failed, 1),
                    async (tokenId, token) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        return await scope.ServiceProvider.GetRequiredService<IAdminPermissionLookup>().IsTokenLiveAsync(tokenId, token);
                    });
                    if (failed != 0 && Interlocked.Exchange(ref outage, 1) == 0)
                        logger.LogWarning("Admin SignalR permission revalidation checks are failing.");
                    if (failed == 0 && Interlocked.Exchange(ref outage, 0) != 0)
                        logger.LogInformation("Admin SignalR permission revalidation checks recovered.");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Admin SignalR permission revalidation was canceled unexpectedly.");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("Admin SignalR permission revalidation failed ({ExceptionType}).", exception.GetType().Name);
                }
                PassCompleted?.Invoke();
                lock (recheckSync)
                {
                    if (pendingRecheck && !cancellationToken.IsCancellationRequested)
                    {
                        pendingRecheck = false;
                        continue;
                    }
                    recheckRunning = false;
                    return;
                }
            }
        }
        finally
        {
            lock (recheckSync)
            {
                pendingRecheck = false;
                recheckRunning = false;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        localNotifier.Requested -= OnLocalRequest;
        await base.StopAsync(cancellationToken);
    }
}

public sealed class AdminPermissionRevalidationOptions
{
    public TimeSpan Interval { get; set; } = AdminPermissionRevalidationService.DefaultInterval;
    public TimeSpan RecheckGrace { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed class AdminPermissionRevalidationOptionsValidator : IValidateOptions<AdminPermissionRevalidationOptions>
{
    private static readonly TimeSpan MinimumTimerDelay = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);

    public ValidateOptionsResult Validate(string? name, AdminPermissionRevalidationOptions options)
    {
        var failures = new List<string>();
        if (options.Interval < MinimumTimerDelay || options.Interval > MaximumTimerDelay)
            failures.Add("AdminPermissionRevalidation:Interval must be between 1 ms and the maximum timer delay.");
        if (options.CheckTimeout < MinimumTimerDelay || options.CheckTimeout > MaximumTimerDelay)
            failures.Add("AdminPermissionRevalidation:CheckTimeout must be between 1 ms and the maximum timer delay.");
        if (options.RecheckGrace < TimeSpan.Zero)
            failures.Add("AdminPermissionRevalidation:RecheckGrace must be zero or greater.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class AdminPermissionRevalidationOptionsServiceCollectionExtensions
{
    public static IServiceCollection AddAdminPermissionRevalidationOptions(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AdminPermissionRevalidationOptions>, AdminPermissionRevalidationOptionsValidator>();
        services.AddOptions<AdminPermissionRevalidationOptions>()
            .Bind(configuration.GetSection("AdminPermissionRevalidation"))
            .ValidateOnStart();
        return services;
    }
}
