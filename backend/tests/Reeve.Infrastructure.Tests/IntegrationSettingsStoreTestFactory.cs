using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests;

internal static class IntegrationSettingsStoreTestFactory
{
    public static IntegrationSettingsStore Create(ReeveDbContext db, IDataProtectionProvider protector, ILogger<IntegrationSettingsStore> logger) =>
        new(db, protector, logger, new Reeve.Infrastructure.Observability.KnownSecretRegistry(), new Fakes.InMemoryInstanceConfigWriteCoordinator(db), new Reeve.Infrastructure.Tests.Fakes.PassThroughConfigChangeWriter());
}
