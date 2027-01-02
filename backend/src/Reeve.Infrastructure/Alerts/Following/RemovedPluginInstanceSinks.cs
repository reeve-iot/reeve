using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Alerts.Following;

internal sealed class RemovedPluginInstanceSinks(ISystemClock clock) : IFollow<PluginInstanceRemoved>
{
    public Task HandleAsync(PluginInstanceRemoved happened, IEventContext context, CancellationToken ct) =>
        AlertDeliverySinks.ForgetAsync(context.Database, happened.InstanceId, clock.UtcNow, ct);
}
