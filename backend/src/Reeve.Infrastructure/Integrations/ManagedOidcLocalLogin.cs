using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Integrations;

public static class OidcAdministratorLink
{
    public static Task<bool> ExistsAsync(ReeveDbContext db, IReadOnlySet<string> issuers, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(
            user => user.UserRoles.Any(role => role.RoleId == SeedIds.AdministratorRoleId) &&
                    user.ExternalIdentityLinks.Any(link => issuers.Contains(link.Issuer)),
            cancellationToken);
}

public sealed class ManagedOidcLocalLogin
{
    public const string AlertFeature = ManagedConfigurationError.OidcLocalLoginRule;

    private readonly object gate = new();
    private volatile Verdict? verdict;
    private volatile OidcConfig? announced;
    private TaskCompletionSource next = NewSource();

    public Task Next
    {
        get
        {
            lock (gate) return next.Task;
        }
    }

    public bool Holds(OidcConfig config) => verdict is { } known && ReferenceEquals(known.Config, config) && known.Holds;

    public OidcConfig Effective(OidcConfig config) =>
        config.DisableLocalLogin && !Holds(config) ? config with { DisableLocalLogin = false } : config;

    public void Record(OidcConfig config, bool holds) => verdict = new Verdict(config, holds);

    public OidcConfig? Announced => announced;

    public void Changed(OidcConfig config)
    {
        TaskCompletionSource released;
        lock (gate)
        {
            announced = config;
            released = next;
            next = NewSource();
        }

        released.TrySetResult();
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Verdict(OidcConfig Config, bool Holds);
}

public sealed class ManagedOidcLocalLoginMonitor(
    IServiceScopeFactory scopes,
    IFeatureConfig<OidcConfig> feature,
    ManagedOidcLocalLogin localLogin,
    IManagedConfigurationReporter reporter,
    TimeProvider time,
    ILogger<ManagedOidcLocalLoginMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public async Task<OidcConfig?> EvaluateAsync(CancellationToken cancellationToken)
    {
        if ((localLogin.Announced ?? feature.TryGet()) is not { } config) return null;
        if (!config.DisableLocalLogin)
        {
            localLogin.Record(config, true);
            reporter.Valid(ManagedOidcLocalLogin.AlertFeature);
            return config;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var holds = await OidcAdministratorLink.ExistsAsync(db, config.Providers.Select(provider => provider.Issuer).ToHashSet(), cancellationToken);
        localLogin.Record(config, holds);
        if (holds) reporter.Valid(ManagedOidcLocalLogin.AlertFeature);
        else
            reporter.Invalid(
                ManagedOidcLocalLogin.AlertFeature,
                "DisableLocalLogin is not applied because no administrator has an identity linked to a declared provider; local login stays enabled");
        return config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var woken = localLogin.Next;
            try
            {
                await EvaluateAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The managed OIDC local-login rule could not be evaluated; local login stays enabled.");
            }

            await Task.WhenAny(woken, Task.Delay(Interval, time, stoppingToken));
        }
    }
}
