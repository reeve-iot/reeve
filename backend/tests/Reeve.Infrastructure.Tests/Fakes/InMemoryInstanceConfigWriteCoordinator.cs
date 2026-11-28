using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Fakes;

internal sealed class InMemoryInstanceConfigWriteCoordinator(ReeveDbContext db) : IInstanceConfigWriteCoordinator
{
    public async Task ExecuteAsync(Guid instanceId, Func<IReadOnlyCollection<string>, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        var instance = await db.PluginInstances.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == instanceId, cancellationToken);
        var names = instance is null
            ? Array.Empty<string>()
            : Reeve.Infrastructure.Plugins.PluginSensitiveFields.Union(null, instance.SensitiveFieldNamesJson).ToArray();
        await write(names, cancellationToken);
    }
}
