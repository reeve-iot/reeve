using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class EmptyInstallRecords
{
    internal static IServiceScopeFactory Scopes() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("empty-records-" + Guid.NewGuid().ToString("N")))
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
}
