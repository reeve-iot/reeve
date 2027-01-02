using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Following;

internal static class OpenAlertSubjects
{
    public static async Task<IReadOnlyList<Guid>> ReadAsync(ReeveDbContext db, string kind, string parameter,
        CancellationToken cancellationToken)
    {
        var stored = await db.AlertRows.AsNoTracking().Where(row => row.Kind == kind && row.Active)
            .Select(row => row.ParametersJson).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<Guid>();
        foreach (var json in stored)
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (values is not null && values.TryGetValue(parameter, out var raw) && Guid.TryParse(raw, out var id)) ids.Add(id);
        }

        return ids;
    }
}
