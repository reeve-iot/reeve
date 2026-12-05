using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class EmptyInstallRecords
{
    internal static IServiceScopeFactory Scopes() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("empty-records-" + Guid.NewGuid().ToString("N")))
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    internal static IServiceScopeFactory Scopes(string pluginTypeId, string version, Guid repositoryId, Reeve.Application.Auditing.IAuditWriter? audit = null)
    {
        var database = "records-" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        if (audit is not null)
            services.AddSingleton(audit);
        var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstallations.Add(new Reeve.Domain.Entities.PluginInstallation(
                repositoryId, pluginTypeId, version, Guid.NewGuid(), DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        return provider.GetRequiredService<IServiceScopeFactory>();
    }
}
