using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Security;

[Collection("InfrastructureIntegration")]
public sealed class BlockedEgressWriterTests
{
    private static (BlockedEgressWriter Writer, BlockedEgressRecorder Recorder) Build(
        ReeveDbContext dbContext, EgressLogOptions options, TestClock? clock = null)
    {
        var recorder = new BlockedEgressRecorder(Options.Create(options));

        var services = new ServiceCollection();
        services.AddSingleton(dbContext);
        services.AddKeyedSingleton(Reeve.Infrastructure.Alerts.CoalescingAlertRegistry.StoreKey,
            Substitute.For<Reeve.Application.Alerts.IAlertRegistry>());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var writer = new BlockedEgressWriter(
            recorder, scopeFactory, Options.Create(options), clock ?? new TestClock(DateTimeOffset.UtcNow),
            NullLogger<BlockedEgressWriter>.Instance, new OpenEgressAlerts());

        return (writer, recorder);
    }

    private static BlockedEgressSignal Signal(
        string host = "evil.example", string reason = "BlockedPrivateIp", int? port = 443) =>
        new(host, port, "https", "10.0.0.1", reason, "core:webhook", null, null, null, null);

    [Fact]
    public async Task Identical_signals_coalesce_into_one_row_with_OccurrenceCount_N_and_ordered_bounds()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });

        const int n = 7;
        for (var i = 0; i < n; i++) recorder.Record(Signal());

        var written = await writer.FlushOnceAsync(CancellationToken.None);

        written.Should().Be(n, "it counts the signals read, not the rows written");
        var rows = await db.BlockedEgressEvents.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle();
        rows[0].OccurrenceCount.Should().Be(n);
        rows[0].Host.Should().Be("evil.example");
        rows[0].FirstSeenUtc.Should().BeOnOrBefore(rows[0].LastSeenUtc);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task A_target_refused_over_and_over_fills_one_row_an_hour(int windows)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var hour = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(hour);
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 }, clock);

        for (var window = 0; window < windows; window++)
        {
            clock.UtcNow = hour.AddSeconds(2 * window);
            recorder.Record(Signal());
            recorder.Record(Signal());
            await writer.FlushOnceAsync(CancellationToken.None);
        }

        clock.UtcNow = hour.AddHours(1);
        recorder.Record(Signal());
        await writer.FlushOnceAsync(CancellationToken.None);

        var rows = await db.BlockedEgressEvents.AsNoTracking().OrderBy(row => row.FirstSeenUtc).ToListAsync();
        rows.Select(row => (row.FirstSeenUtc, row.LastSeenUtc, row.OccurrenceCount)).Should().Equal(
            (hour, hour.AddSeconds(2 * (windows - 1)), 2 * windows),
            (hour.AddHours(1), hour.AddHours(1), 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Refusals_of_many_workflow_runs_in_an_hour_fill_one_row_that_shows_the_latest_run(int refusalsPerWindow)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var hour = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(hour);
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 }, clock);
        Guid[] runs = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        foreach (var window in runs.Chunk(refusalsPerWindow))
        {
            clock.UtcNow = clock.UtcNow.AddSeconds(2);
            foreach (var run in window)
            {
                recorder.Record(Signal() with { WorkflowExecutionId = run });
            }

            await writer.FlushOnceAsync(CancellationToken.None);
        }

        var row = await db.BlockedEgressEvents.AsNoTracking().SingleAsync();
        (row.OccurrenceCount, row.WorkflowExecutionId).Should().Be((runs.Length, runs[^1]));
    }

    [Fact]
    public async Task A_run_refused_in_a_new_hour_starts_a_new_row_and_leaves_the_earlier_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var hour = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(hour);
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 }, clock);
        Guid[] runs = [Guid.NewGuid(), Guid.NewGuid()];

        foreach (var run in runs)
        {
            recorder.Record(Signal() with { WorkflowExecutionId = run });
            await writer.FlushOnceAsync(CancellationToken.None);
            clock.UtcNow = clock.UtcNow.AddHours(1);
        }

        var rows = await db.BlockedEgressEvents.AsNoTracking().OrderBy(row => row.FirstSeenUtc).ToListAsync();
        rows.Select(row => (row.OccurrenceCount, row.WorkflowExecutionId)).Should().Equal((1, runs[0]), (1, runs[1]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refusals_of_two_users_keep_a_row_each(bool inOneWindow)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        Guid[] users = [Guid.NewGuid(), Guid.NewGuid()];

        foreach (var user in users)
        {
            recorder.Record(Signal() with { ActorUserId = user });
            if (!inOneWindow)
            {
                await writer.FlushOnceAsync(CancellationToken.None);
            }
        }

        await writer.FlushOnceAsync(CancellationToken.None);

        (await db.BlockedEgressEvents.AsNoTracking().Select(row => row.ActorUserId!.Value).ToListAsync()).Should().BeEquivalentTo(users);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(40)]
    public async Task A_window_of_repeated_refusals_is_one_read_and_one_write_whatever_the_number_of_targets(int targets)
    {
        await using var source = await TestDbContextFactory.CreateAsync();
        var commands = new CommandCounter();
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(source.Database.GetConnectionString())
            .UseTimescaleDb()
            .AddInterceptors(commands)
            .Options);
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        await RefuseAllAsync();
        var before = commands.Total;

        await RefuseAllAsync();

        (commands.Total - before).Should().Be(2);
        (await db.BlockedEgressEvents.AsNoTracking().Select(row => row.OccurrenceCount).ToListAsync())
            .Should().HaveCount(targets).And.OnlyContain(count => count == 2);

        async Task RefuseAllAsync()
        {
            for (var target = 0; target < targets; target++)
            {
                recorder.Record(Signal(host: $"host-{target}.example"));
            }

            await writer.FlushOnceAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_row_that_is_gone_is_written_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        recorder.Record(Signal());
        await writer.FlushOnceAsync(CancellationToken.None);
        await db.BlockedEgressEvents.ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        recorder.Record(Signal());
        await writer.FlushOnceAsync(CancellationToken.None);

        (await db.BlockedEgressEvents.AsNoTracking().SingleAsync()).OccurrenceCount.Should().Be(1);
    }

    [Fact]
    public async Task Distinct_keys_produce_distinct_rows()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });

        recorder.Record(Signal(host: "a.example", reason: "BlockedPrivateIp"));
        recorder.Record(Signal(host: "b.example", reason: "BlockedPrivateIp"));
        recorder.Record(Signal(host: "a.example", reason: "HostNotAllowlisted"));

        var written = await writer.FlushOnceAsync(CancellationToken.None);

        written.Should().Be(3);
        (await db.BlockedEgressEvents.AsNoTracking().CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Per_host_cap_sheds_excess_distinct_rows()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 2 });

        recorder.Record(Signal(host: "noisy.example", reason: "R1"));
        recorder.Record(Signal(host: "noisy.example", reason: "R2"));
        recorder.Record(Signal(host: "noisy.example", reason: "R3"));

        var written = await writer.FlushOnceAsync(CancellationToken.None);

        written.Should().Be(3, "a shed signal was still read");
        writer.SheddedCount.Should().Be(1);
        (await db.BlockedEgressEvents.AsNoTracking().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_host_longer_than_the_column_is_truncated_so_it_cannot_fail_the_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        recorder.Record(Signal(host: new string('a', 300) + ".example"));
        recorder.Record(Signal(host: "fine.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        var hosts = await db.BlockedEgressEvents.AsNoTracking().Select(e => e.Host).ToListAsync();
        hosts.Should().HaveCount(2);
        hosts.Should().NotBeEmpty().And.OnlyContain(host => host.Length <= 255);
        hosts.Should().Contain("fine.example");
    }

    [Fact]
    public async Task Over_long_scheme_address_and_plugin_fields_are_truncated_so_they_cannot_fail_the_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        recorder.Record(Signal(host: "long-scheme.example", reason: "NonHttpScheme") with
        {
            Scheme = new string('s', 40),
            ResolvedIp = "fe80::1%" + new string('i', 100),
            PluginTypeId = new string('p', 300),
        });
        recorder.Record(Signal(host: "fine.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        var rows = await db.BlockedEgressEvents.AsNoTracking().ToListAsync();
        rows.Select(e => e.Host).Should().BeEquivalentTo("long-scheme.example", "fine.example");
        rows.Single(e => e.Host == "long-scheme.example").Scheme.Should().StartWith("sss");
    }

    [Fact]
    public async Task A_denial_with_no_host_keeps_a_none_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (writer, recorder) = Build(db, new EgressLogOptions { FlushBatchSize = 100, PerHostPerWindowCap = 50 });
        recorder.Record(Signal(host: string.Empty, reason: "NotAbsoluteUri"));

        await writer.FlushOnceAsync(CancellationToken.None);

        (await db.BlockedEgressEvents.AsNoTracking().Select(e => e.Host).ToListAsync()).Should().Equal("(none)");
    }
}
