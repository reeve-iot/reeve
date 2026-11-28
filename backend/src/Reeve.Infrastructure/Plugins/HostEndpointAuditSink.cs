using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Auditing;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class HostEndpointAuditSink(IServiceScopeFactory scopeFactory) : IPluginAuditSink
{
    public async Task WriteAsync(
        string action,
        string entityType,
        Guid? entityId = null,
        Guid? actorUserId = null,
        object? metadata = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await writer.WriteAsync(
            new AuditEntry(actorUserId, action, entityType, entityId, metadata),
            cancellationToken);
    }
}
