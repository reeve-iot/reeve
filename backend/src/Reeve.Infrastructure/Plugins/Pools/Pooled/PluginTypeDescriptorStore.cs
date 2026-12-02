using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public sealed partial class PluginTypeDescriptorStore(
    IServiceScopeFactory scopes,
    TimeProvider timeProvider,
    ILogger<PluginTypeDescriptorStore> logger) : IPluginTypeDescriptorStore
{
    public async Task<PluginTypeDescriptor?> FindAsync(string poolId, string pluginTypeId, string assemblySha256, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId.ToLowerInvariant();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var json = await db.PluginTypeDescriptorRecords
            .AsNoTracking()
            .Where(record => record.PoolId == poolId
                && record.PluginTypeId == typeId
                && record.AssemblySha256 == assemblySha256
                && record.Build == PoolBuild.Current)
            .Select(record => record.DescriptorJson)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginTypeDescriptor);
        }
        catch (JsonException exception)
        {
            LogRowUnreadable(logger, exception, poolId, typeId, assemblySha256, PoolBuild.Current);
            return null;
        }
    }

    public async Task SaveAsync(string poolId, PluginTypeDescriptor descriptor, string assemblySha256, CancellationToken cancellationToken)
    {
        var typeId = descriptor.PluginTypeId.ToLowerInvariant();
        var json = JsonSerializer.Serialize(descriptor, PoolPluginJson.Default.PluginTypeDescriptor);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var existing = await db.PluginTypeDescriptorRecords
            .FirstOrDefaultAsync(
                record => record.PoolId == poolId
                    && record.PluginTypeId == typeId
                    && record.AssemblySha256 == assemblySha256
                    && record.Build == PoolBuild.Current,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            db.PluginTypeDescriptorRecords.Add(new PluginTypeDescriptorRecord
            {
                PoolId = poolId,
                PluginTypeId = typeId,
                AssemblySha256 = assemblySha256,
                Build = PoolBuild.Current,
                DescriptorJson = json,
                CreatedAtUtc = timeProvider.GetUtcNow(),
            });
        }
        else
        {
            existing.DescriptorJson = json;
            existing.CreatedAtUtc = timeProvider.GetUtcNow();
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored descriptor of pool {PoolId}, plugin type {PluginTypeId}, assembly {AssemblySha256} and build {Build} cannot be read and counts as missing; the next describe replaces it.")]
    private static partial void LogRowUnreadable(ILogger logger, Exception exception, string poolId, string pluginTypeId, string assemblySha256, string build);
}
