using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class HealthAlertPass(
    IServiceScopeFactory scopes, IEnumerable<HealthAlertCheckRegistration> checks, ILogger<HealthAlertPass> logger)
{
    internal static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    public async Task RunAsync(long pass, CancellationToken cancellationToken)
    {
        foreach (var registration in checks)
        {
            await RunCheckAsync(registration.Check, pass, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunCheckAsync(Type type, long pass, CancellationToken cancellationToken)
    {
        var name = type.Name;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var check = (IHealthAlertCheck)scope.ServiceProvider.GetRequiredService(type);
            name = check.Name;
            if (pass % Math.Max(1, check.Every.Ticks / Period.Ticks) == 0)
            {
                await check.RunAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The health check {Check} failed; its next run tries again.", name);
        }
    }
}
