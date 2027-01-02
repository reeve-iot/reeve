using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Notifications;

public sealed record DeliveryState(bool Pending);

public static class DeliveriesConfigGroup
{
    public static IServiceCollection AddDeliveriesConfigGroup(this IServiceCollection services) =>
        services.AddStatementConfigSnapshot<DeliveryState, DeliveryState>(
            ConfigGroup.Deliveries,
            async (db, ct) => new DeliveryState(
                await db.AlertDeliveryOutbox.AnyAsync(row => row.State == "Pending", ct).ConfigureAwait(false)),
            (stored, _) => stored);
}
