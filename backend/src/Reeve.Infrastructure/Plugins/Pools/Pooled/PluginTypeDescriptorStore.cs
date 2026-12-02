using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public sealed class PluginTypeDescriptorStore(IServiceScopeFactory scopes, TimeProvider timeProvider) : IPluginTypeDescriptorStore
{
    public async Task<PluginTypeDescriptor?> FindAsync(string pluginTypeId, string assemblySha256, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId.ToLowerInvariant();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var json = await db.PluginTypeDescriptorRecords
            .AsNoTracking()
            .Where(record => record.PluginTypeId == typeId
                && record.AssemblySha256 == assemblySha256
                && record.SchemaNumber == PluginTypeDescriptor.SchemaNumber)
            .Select(record => record.DescriptorJson)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return json is null ? null : JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginTypeDescriptor);
    }

    public async Task SaveAsync(PluginTypeDescriptor descriptor, string assemblySha256, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginTypeDescriptorRecords.Add(new PluginTypeDescriptorRecord
        {
            PluginTypeId = descriptor.PluginTypeId.ToLowerInvariant(),
            AssemblySha256 = assemblySha256,
            SchemaNumber = PluginTypeDescriptor.SchemaNumber,
            DescriptorJson = JsonSerializer.Serialize(descriptor, PoolPluginJson.Default.PluginTypeDescriptor),
            CreatedAtUtc = timeProvider.GetUtcNow(),
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
        }
    }
}
