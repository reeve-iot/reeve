using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class IntegrationSettingsStoreTestFactory
{
    public static IntegrationSettingsStore Create(ReeveDbContext db, IDataProtectionProvider protector, ILogger<IntegrationSettingsStore> logger) =>
        new(db, protector, logger, new Reeve.Infrastructure.Observability.KnownSecretRegistry(), new EfInstanceConfigWriteCoordinator(db), new Reeve.Infrastructure.Cluster.EfConfigChangeWriter(db, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>()));
}
