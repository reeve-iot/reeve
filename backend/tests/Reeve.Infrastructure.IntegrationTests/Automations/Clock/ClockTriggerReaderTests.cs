using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Clock;

[Collection("InfrastructureIntegration")]
public sealed class ClockTriggerReaderTests : IAsyncLifetime
{
    private ReeveDbContext db = null!;
    private ServiceProvider services = null!;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;
        services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb())
            .AddTriggerMarks()
            .BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Only_enabled_triggers_of_automations_that_run_are_read()
    {
        var enabled = await ClockSeed.CronAsync(db, "0 7 * * *");
        await ClockSeed.CronAsync(db, "0 7 * * *", isEnabled: false);
        await ClockSeed.CronAsync(db, "0 7 * * *", isAutomationEnabled: false);
        await ClockSeed.HoldAsync(db, (await ClockSeed.CronAsync(db, "0 7 * * *")).AutomationId);
        await ClockSeed.HoldAsync(db, (await ClockSeed.CronAsync(db, "0 7 * * *", isAutomationEnabled: false)).AutomationId);
        await ClockSeed.HoldAsync(db, (await ClockSeed.SunsetAsync(db)).AutomationId);

        var read = await ReadAsync();

        var trigger = read.Should().ContainSingle().Subject;
        trigger.Id.Should().Be(enabled.Id);
        trigger.AutomationId.Should().Be(enabled.AutomationId);
        trigger.AutomationName.Should().Be("Porch light");
        trigger.CreatedAtUtc.Should().Be(ClockSeed.LongAgo);
    }

    [Fact]
    public async Task A_trigger_carries_its_own_mark_and_none_that_belongs_to_a_subject()
    {
        var marked = await ClockSeed.CronAsync(db, "0 7 * * *");
        var limited = await ClockSeed.CronAsync(db, "0 7 * * *");
        var marks = services.GetRequiredService<ITriggerMarks>();
        await marks.TryAdvanceAsync(marked.Id, ClockSeed.Noon, CancellationToken.None);
        await marks.TryTakeIntervalAsync(limited.Id, "device", TimeSpan.FromMinutes(1), CancellationToken.None);

        var read = await ReadAsync();

        read.Single(trigger => trigger.Id == marked.Id).Mark.Should().Be(ClockSeed.Noon);
        read.Single(trigger => trigger.Id == limited.Id).Mark.Should().BeNull();
    }

    private Task<IReadOnlyList<ClockTrigger>> ReadAsync() =>
        new ClockTriggerReader(services.GetRequiredService<IServiceScopeFactory>()).ReadEnabledAsync(CancellationToken.None);
}
