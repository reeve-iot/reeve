using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts;

public sealed class EfOpenAlertReader(IServiceScopeFactory scopeFactory) : IOpenAlertReader
{
    public async Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var wanted = kinds.ToArray();
        var rows = await db.AlertRows.AsNoTracking()
            .Where(row => row.State == AlertState.Open && wanted.Contains(row.Kind))
            .Select(row => new { row.Fingerprint, row.Kind, row.ParametersJson, row.MetadataJson, row.Message })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(row => new OpenAlertRef(row.Fingerprint, row.Kind,
            JsonSerializer.Deserialize<Dictionary<string, string>>(row.ParametersJson) ?? [], row.MetadataJson, row.Message)).ToList();
    }
}
