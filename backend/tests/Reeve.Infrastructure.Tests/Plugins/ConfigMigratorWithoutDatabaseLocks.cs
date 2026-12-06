using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class ConfigMigratorWithoutDatabaseLocks(
    ReeveDbContext db,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<PluginSensitiveConfigMigrator> logger) : PluginSensitiveConfigMigrator(db, dataProtectionProvider, logger)
{
    public override Task EncryptInstanceAsync(
        Guid instanceId, string pluginTypeId, IReadOnlyCollection<string> sensitiveFieldNames, CancellationToken ct) =>
        Task.CompletedTask;
}
