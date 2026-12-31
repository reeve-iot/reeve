using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal sealed class HistoryRefusal : DbCommandInterceptor
{
    private volatile bool active;

    public async Task WhileRefusedAsync(InfrastructureDeviceEventSink sink, Func<Task> report)
    {
        active = true;
        await report();
        var store = () => sink.WaitForSinkFlushAsync();
        await store.Should().ThrowAsync<TimeoutException>().WithMessage("The database did not take the history.");
        active = false;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        active && command.CommandText.Contains("INSERT INTO telemetry.", StringComparison.Ordinal)
            ? throw new TimeoutException("The database did not take the history.")
            : ValueTask.FromResult(result);
}
