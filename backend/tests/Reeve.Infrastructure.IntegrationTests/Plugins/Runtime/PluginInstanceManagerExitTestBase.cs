using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

public abstract class PluginInstanceManagerExitTestBase : PluginInstanceManagerExitTestCore
{
    protected readonly string _databaseName = "pim_exit_" + Guid.NewGuid().ToString("N");

    protected readonly ReeveDbContext _db;

    protected PluginInstanceManagerExitTestBase()
    {
        _db = TestDbContextFactory.Create(_databaseName);
        AddInstance(_instanceId, TypeId);
    }

    public override void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
        base.Dispose();
    }

    protected void AddInstance(Guid id, string typeId)
    {
        _db.PluginInstances.Add(new PluginInstance(id, typeId, "Instance", true, DateTimeOffset.UtcNow));
        _db.SaveChanges();
    }

    protected void Pin(string version)
    {
        _db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), TypeId, version, Guid.NewGuid(), DateTimeOffset.UtcNow));
        _db.SaveChanges();
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddAlertStore();
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(_ => _audit);
        services.AddScoped(provider => Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();
}
