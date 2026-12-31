using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal interface IHistoryStore
{
    Task AppendAsync(IReadOnlyList<HistoryRow> rows, CancellationToken cancellationToken);
}

internal sealed class HistoryStore(IServiceScopeFactory scopes) : IHistoryStore
{
    public async Task AppendAsync(IReadOnlyList<HistoryRow> rows, CancellationToken cancellationToken)
    {
        var telemetry = new TelemetryBatch();
        var changes = new StateEventBatch();
        foreach (var row in rows)
        {
            switch (row)
            {
                case HistoryRow.Reading reading:
                    telemetry.Add(reading.Sample);
                    break;
                case HistoryRow.Change change:
                    changes.Add(change.Event);
                    break;
            }
        }

        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await telemetry.WriteAsync(database, cancellationToken).ConfigureAwait(false);
        await changes.WriteAsync(database, cancellationToken).ConfigureAwait(false);
    }
}
