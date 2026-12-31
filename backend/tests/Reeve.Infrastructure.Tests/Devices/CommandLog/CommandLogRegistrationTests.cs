using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.CommandLog;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.CommandLog;

public sealed class CommandLogRegistrationTests
{
    [Fact]
    public async Task A_row_still_waiting_when_the_silo_has_stopped_is_stored()
    {
        var store = new RecordingCommandLogStore();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddCommandLogWriter();
        services.AddSingleton<ICommandLogStore>(store);
        await using var provider = services.BuildServiceProvider();
        var row = new DeviceCommandLog(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "on", "[]", CommandExecutionStatus.Accepted, DateTimeOffset.UnixEpoch);
        provider.GetRequiredService<CommandLogWriter>().Add(row);

        foreach (var work in provider.GetServices<IAfterSiloStop>())
        {
            await work.AfterSiloStopAsync(TestContext.Current.CancellationToken);
        }

        store.Rows.Select(stored => stored.Id).Should().Equal(row.Id);
    }
}
