using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Marks;

[Collection("InfrastructureIntegration")]
public sealed class TriggerMarksTests : IAsyncLifetime
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly DateTimeOffset Moment = TriggerMarkSeed.Moment;

    private readonly FakeTimeProvider time = new(Moment);
    private readonly CommandCounter commands = new();
    private ReeveDbContext db = null!;
    private ServiceProvider provider = null!;
    private ITriggerMarks marks = null!;
    private Guid triggerId;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddDbContext<ReeveDbContext>(options =>
            options.UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors(commands));
        services.AddTriggerMarks();
        provider = services.BuildServiceProvider();
        marks = provider.GetRequiredService<ITriggerMarks>();
        triggerId = (await TriggerMarkSeed.TriggersAsync(db, "Cron"))[0];
    }

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        await db.DisposeAsync();
    }

    [Fact]
    public async Task Ten_parallel_advances_to_one_time_let_exactly_one_write()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => AdvanceAsync(Moment)));

        results.Should().ContainSingle(written => written);
    }

    [Fact]
    public async Task Only_a_later_time_advances_the_mark()
    {
        await AdvanceAsync(Moment);

        (await AdvanceAsync(Moment.AddMinutes(-1))).Should().BeFalse();
        (await AdvanceAsync(Moment.ToOffset(TimeSpan.FromHours(2)))).Should().BeFalse();
        (await AdvanceAsync(Moment.AddMinutes(1).ToOffset(TimeSpan.FromHours(2)))).Should().BeTrue();
    }

    [Fact]
    public async Task Two_parallel_takes_of_an_interval_let_one_through_and_another_subject_is_independent()
    {
        var results = await Task.WhenAll(TakeAsync("person:porch"), TakeAsync("person:porch"));

        results.Should().ContainSingle(taken => taken);
        (await TakeAsync("car:drive")).Should().BeTrue();
    }

    [Fact]
    public async Task An_interval_can_be_taken_again_once_it_has_passed()
    {
        await TakeAsync("person:porch");

        time.Advance(Interval - TimeSpan.FromSeconds(1));
        (await TakeAsync("person:porch")).Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        (await TakeAsync("person:porch")).Should().BeTrue();
    }

    [Fact]
    public async Task Subjects_are_matched_without_regard_to_case_whatever_their_length()
    {
        var shortSubject = "Person:Porch";
        var longSubject = new string('A', 300);

        (await TakeAsync(shortSubject)).Should().BeTrue();
        (await TakeAsync(shortSubject.ToUpperInvariant())).Should().BeFalse();
        (await TakeAsync(longSubject)).Should().BeTrue();
        (await TakeAsync(longSubject.ToLowerInvariant())).Should().BeFalse();
        (await TakeAsync(longSubject + "b")).Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_the_trigger_deletes_its_marks_and_a_later_write_is_refused()
    {
        await AdvanceAsync(Moment);
        await TakeAsync("person:porch");

        await db.AutomationTriggers.Where(trigger => trigger.Id == triggerId).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        (await db.TriggerMarks.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
        (await AdvanceAsync(Moment.AddMinutes(1))).Should().BeFalse();
        (await TakeAsync("person:porch")).Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_that_took_an_interval_refuses_the_next_take_without_a_statement()
    {
        await TakeAsync("person:porch");
        var sent = commands.Total;

        (await TakeAsync("person:porch")).Should().BeFalse();

        commands.Total.Should().Be(sent);
    }

    [Fact]
    public async Task Another_replica_is_refused_by_the_database_once_and_then_from_memory()
    {
        await TakeAsync("person:porch");
        var other = new TriggerMarks(provider.GetRequiredService<IServiceScopeFactory>(), time);
        var sent = commands.Total;

        (await other.TryTakeIntervalAsync(triggerId, "person:porch", Interval, TestContext.Current.CancellationToken)).Should().BeFalse();
        commands.Total.Should().Be(sent + 1);
        (await other.TryTakeIntervalAsync(triggerId, "person:porch", Interval, TestContext.Current.CancellationToken)).Should().BeFalse();
        commands.Total.Should().Be(sent + 1);

        time.Advance(Interval);
        (await other.TryTakeIntervalAsync(triggerId, "person:porch", Interval, TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task A_shorter_interval_applies_at_once()
    {
        await TakeAsync("person:porch");
        time.Advance(TimeSpan.FromMinutes(2));

        (await TakeAsync("person:porch")).Should().BeFalse();
        (await marks.TryTakeIntervalAsync(
            triggerId, "person:porch", TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    private Task<bool> AdvanceAsync(DateTimeOffset handledUpTo) =>
        marks.TryAdvanceAsync(triggerId, handledUpTo, TestContext.Current.CancellationToken);

    private Task<bool> TakeAsync(string subject) =>
        marks.TryTakeIntervalAsync(triggerId, subject, Interval, TestContext.Current.CancellationToken);
}
