using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Security.Reconciling;

public static class EgressConfigGroup
{
    public static IServiceCollection AddEgressConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<List<EgressRow>, EgressAllowlistSnapshot>(
            ConfigGroup.Egress,
            (read, ct) => LoadAsync(read.Db, ct),
            sp =>
            {
                var logger = sp.GetRequiredService<ILogger<EgressAllowlistSnapshot>>();
                return (rows, _) => EgressAllowlistSnapshot.Build(rows, logger);
            });

    internal static Task<List<EgressRow>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.EgressAllowlistEntries.AsNoTracking()
            .Where(entry => entry.Enabled)
            .OrderBy(entry => entry.Id)
            .Select(entry => new EgressRow(entry.Id, entry.Kind, entry.Pattern))
            .ToListAsync(cancellationToken);
}
