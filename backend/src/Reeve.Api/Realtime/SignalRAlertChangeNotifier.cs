using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;

namespace Reeve.Api.Realtime;

public sealed class SignalRAlertChangeNotifier(IHubContext<AdminUpdatesHub> hubContext, IServiceScopeFactory scopeFactory,
    ILogger<SignalRAlertChangeNotifier> logger) : IAlertChangeNotifier
{
    public async Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default)
    {
        if (!AlertKindCatalog.All.TryGetValue(change.Kind, out var kind)) return;
        try
        {
            var payload = new AlertsChangedEvent(change.AlertId);
            if (kind.SubjectType is null)
            {
                await hubContext.Clients.Group(AdminHubGroups.Permission(kind.ViewPermission))
                    .SendAsync(AdminUpdatesHub.AlertsChangedMethod, payload, cancellationToken).ConfigureAwait(false);
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var audience = await scope.ServiceProvider.GetRequiredService<IAlertAudience>()
                .UsersWhoMaySeeAsync(change.AlertId, cancellationToken).ConfigureAwait(false);
            if (audience.Count == 0) return;
            await hubContext.Clients.Groups(audience.Select(userId => AdminHubGroups.UserFor(kind.SubjectType.Value, userId)).ToArray())
                .SendAsync(AdminUpdatesHub.AlertsChangedMethod, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to push AlertsChanged for alert {AlertId}; the next read reconciles.", change.AlertId);
        }
    }
}
