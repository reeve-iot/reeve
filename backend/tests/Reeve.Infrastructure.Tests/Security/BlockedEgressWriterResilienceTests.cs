using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class BlockedEgressWriterResilienceTests
{
    private static BlockedEgressSignal Signal(string host) =>
        new(host, 443, "https", "10.0.0.1", "BlockedPrivateIp", "core:webhook", null, null, null, null);

    [Fact]
    public async Task Writer_survives_a_failing_flush_and_keeps_persisting_subsequent_events()
    {
        var interceptor = new ThrowOnceOnSaveInterceptor();
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"beq-resilience-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var alerts = Substitute.For<IAlertRegistry>();
        var scopeFactory = Scopes(options, alerts);

        var egressOptions = new EgressLogOptions
        {
            FlushWindow = TimeSpan.FromMilliseconds(10),
            FlushBatchSize = 100,
            PerHostPerWindowCap = 50,
        };
        var recorder = new BlockedEgressRecorder(Options.Create(egressOptions));
        var writer = new BlockedEgressWriter(
            recorder, scopeFactory, Options.Create(egressOptions), new TestClock(DateTimeOffset.UtcNow),
            NullLogger<BlockedEgressWriter>.Instance, new OpenEgressAlerts());

        await writer.StartAsync(CancellationToken.None);
        try
        {
            recorder.Record(Signal("first.example"));
            (await WaitUntilAsync(() => interceptor.SaveAttempts >= 1))
                .Should().BeTrue("the first flush must be attempted");

            recorder.Record(Signal("second.example"));
            (await WaitUntilAsync(() => alerts.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.RaiseAsync))))
                .Should().BeTrue("the writer must keep persisting after a failed flush");
            (await ContainsHostAsync(options, "second.example")).Should().BeTrue("the second flush was saved");
            await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
                request.Fingerprint.Kind == "egress.denied" && request.Fingerprint.Parameters["host"] == "second.example"),
                1, Arg.Any<CancellationToken>());

            writer.ExecuteTask.Should().NotBeNull();
            writer.ExecuteTask!.IsCompleted
                .Should().BeFalse("a transient flush failure must not terminate the writer loop");
        }
        finally
        {
            await writer.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<bool> ContainsHostAsync(DbContextOptions<ReeveDbContext> options, string host)
    {
        await using var ctx = new ReeveDbContext(options);
        return await ctx.BlockedEgressEvents.AsNoTracking().AnyAsync(e => e.Host == host);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }
        return condition();
    }

    private sealed class ThrowOnceOnSaveInterceptor : SaveChangesInterceptor
    {
        private int _saveAttempts;

        public int SaveAttempts => Volatile.Read(ref _saveAttempts);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saveAttempts) == 1)
            {
                throw new InvalidOperationException("Simulated transient DB failure on first flush.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static IServiceScopeFactory Scopes(DbContextOptions<ReeveDbContext> options, IAlertRegistry alerts)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(options));
        services.AddKeyedSingleton(Reeve.Infrastructure.Alerts.CoalescingAlertRegistry.StoreKey, alerts);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static (BlockedEgressWriter Writer, BlockedEgressRecorder Recorder, IAlertRegistry Alerts, OpenEgressAlerts Open) Harness(int batchSize = 100)
    {
        var (writer, recorder, alerts, open, _) = HarnessWithDb(batchSize);
        return (writer, recorder, alerts, open);
    }

    private static (BlockedEgressWriter Writer, BlockedEgressRecorder Recorder, IAlertRegistry Alerts, OpenEgressAlerts Open,
        DbContextOptions<ReeveDbContext> Db) HarnessWithDb(int batchSize = 100, int perHostCap = 50)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"beq-alerts-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var alerts = Substitute.For<IAlertRegistry>();
        var open = new OpenEgressAlerts();
        var egress = new EgressLogOptions { FlushWindow = TimeSpan.FromMilliseconds(10), FlushBatchSize = batchSize, PerHostPerWindowCap = perHostCap };
        var recorder = new BlockedEgressRecorder(Options.Create(egress));
        var writer = new BlockedEgressWriter(recorder, Scopes(options, alerts), Options.Create(egress), new TestClock(DateTimeOffset.UtcNow),
            NullLogger<BlockedEgressWriter>.Instance, open);
        return (writer, recorder, alerts, open, options);
    }

    [Fact]
    public async Task A_denial_with_no_host_keeps_its_row_and_does_not_lose_the_windows_other_alerts()
    {
        var (writer, recorder, alerts, _) = Harness();
        recorder.Record(new BlockedEgressSignal(string.Empty, null, null, null, "NotAbsoluteUri", "core:blueprints", null, null, null, null));
        recorder.Record(Signal("ok.example"));

        (await writer.FlushOnceAsync(CancellationToken.None)).Should().Be(2, "both signals are read");

        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Parameters["host"] == "ok.example"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        alerts.ReceivedCalls().Should().HaveCount(1, "a denial with no host has no alert");
    }

    [Fact]
    public async Task One_alert_that_cannot_be_raised_does_not_stop_the_others_or_the_flush()
    {
        var (writer, recorder, alerts, open) = Harness();
        alerts.RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Parameters["host"] == "bad.example"), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("store down")));
        recorder.Record(Signal("bad.example"));
        recorder.Record(Signal("good.example"));

        (await writer.FlushOnceAsync(CancellationToken.None)).Should().Be(2);

        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Parameters["host"] == "good.example"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        open.Contains(EgressAlertFingerprint.TryCreate(Signal("good.example"))!).Should().BeTrue();
        open.Contains(EgressAlertFingerprint.TryCreate(Signal("bad.example"))!).Should().BeFalse("it was never raised");
    }

    [Fact]
    public async Task Repeated_denials_in_one_window_raise_once_with_their_count_and_a_readable_reason()
    {
        var (writer, recorder, alerts, open) = Harness();
        for (var i = 0; i < 3; i++) recorder.Record(Signal("Repeat.Example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r =>
            r.Fingerprint.Kind == "egress.denied"
            && r.Fingerprint.Parameters["host"] == "repeat.example"
            && r.Payload.Message.Contains("repeat.example:443", StringComparison.Ordinal)
            && r.Payload.Message.Contains("private", StringComparison.Ordinal)
            && !r.Payload.Message.Contains("BlockedPrivateIp", StringComparison.Ordinal)
            && r.Payload.FixHint == null && r.Payload.DocsUrl == null),
            3, Arg.Any<CancellationToken>());
        open.Contains(EgressAlertFingerprint.TryCreate(Signal("repeat.example"))!).Should().BeTrue();
    }

    [Fact]
    public async Task Denials_of_two_plugin_instances_raise_separate_alerts()
    {
        var (writer, recorder, alerts, _) = Harness();
        foreach (var instance in new[] { Guid.NewGuid(), Guid.NewGuid() })
            recorder.Record(Signal("same.example") with { Subsystem = "plugin", PluginTypeId = "acme.x", PluginInstanceId = instance });

        await writer.FlushOnceAsync(CancellationToken.None);

        alerts.ReceivedCalls().Select(c => ((AlertRaiseRequest)c.GetArguments()[0]!).Fingerprint.Hash).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Denials_of_two_plugin_types_without_an_instance_raise_separate_alerts()
    {
        var (writer, recorder, alerts, open, db) = HarnessWithDb();
        foreach (var type in new[] { "acme.x", "acme.y" })
            recorder.Record(Signal("same.example") with { Subsystem = "plugin", PluginTypeId = type, PluginInstanceId = null });
        recorder.Record(Signal("same.example") with { Subsystem = "plugin", PluginTypeId = "acme.x", PluginInstanceId = Guid.NewGuid() });

        await writer.FlushOnceAsync(CancellationToken.None);

        var raised = alerts.ReceivedCalls().Select(c => ((AlertRaiseRequest)c.GetArguments()[0]!).Fingerprint).ToList();
        raised.Select(fingerprint => fingerprint.Hash).Distinct().Should().HaveCount(3);
        raised.Should().OnlyContain(fingerprint => fingerprint.Parameters["subsystem"].StartsWith("plugin", StringComparison.Ordinal));
        raised.Count(fingerprint => fingerprint.Parameters.ContainsKey("pluginInstanceId")).Should().Be(1);
        raised.ForEach(fingerprint => open.Contains(fingerprint).Should().BeTrue());
        await using var context = new ReeveDbContext(db);
        var rows = await context.BlockedEgressEvents.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(3).And.OnlyContain(row => row.Subsystem == "plugin");
        rows.Count(row => row.PluginInstanceId == null).Should().Be(2);
    }

    [Fact]
    public async Task Repeated_denials_of_a_type_scope_raise_once_with_their_count()
    {
        var (writer, recorder, alerts, _) = Harness();
        for (var i = 0; i < 3; i++)
            recorder.Record(Signal("same.example") with { Subsystem = "plugin", PluginTypeId = "acme.x", PluginInstanceId = null });

        await writer.FlushOnceAsync(CancellationToken.None);

        await alerts.Received(1).RaiseAsync(Arg.Any<AlertRaiseRequest>(), 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_alert_of_an_instances_denial_keeps_its_fingerprint()
    {
        var (writer, recorder, alerts, _) = Harness();
        var instance = Guid.NewGuid();
        recorder.Record(Signal("same.example") with { Subsystem = "plugin", PluginTypeId = "acme.x", PluginInstanceId = instance });

        await writer.FlushOnceAsync(CancellationToken.None);

        var raised = alerts.ReceivedCalls().Select(c => (AlertRaiseRequest)c.GetArguments()[0]!).Should().ContainSingle().Subject;
        raised.Fingerprint.Hash.Should().Be(EgressAlertFingerprint.TryCreate("plugin", instance, "same.example", 443)!.Hash);
    }

    [Fact]
    public async Task The_shutdown_drain_goes_on_past_a_window_whose_signals_could_not_be_recorded()
    {
        var (writer, recorder, alerts, _) = Harness(batchSize: 1);
        recorder.Record(Signal("malformed.example") with { Reason = " " });
        recorder.Record(Signal("good.example"));

        await writer.StopAsync(CancellationToken.None);

        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Parameters["host"] == "good.example"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_shutdown_drain_goes_on_past_a_window_whose_rows_were_all_shed()
    {
        var (writer, recorder, _, _, _) = HarnessWithDb(batchSize: 1, perHostCap: 0);
        recorder.Record(Signal("first.example"));
        recorder.Record(Signal("second.example"));

        await writer.StopAsync(CancellationToken.None);

        writer.SheddedCount.Should().Be(2, "the second window was still read after the first kept no row");
    }

    [Fact]
    public async Task A_host_longer_than_its_column_is_stored_truncated_and_does_not_cost_the_window_its_other_rows()
    {
        var (writer, recorder, alerts, _, db) = HarnessWithDb();
        recorder.Record(Signal(new string('a', 300) + ".example"));
        recorder.Record(Signal("fine.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        await using var context = new ReeveDbContext(db);
        var hosts = await context.BlockedEgressEvents.AsNoTracking().Select(e => e.Host).ToListAsync();
        hosts.Should().HaveCount(2).And.Contain("fine.example");
        hosts.Should().NotBeEmpty().And.OnlyContain(host => host.Length <= 255);
        await alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(r => r.Fingerprint.Parameters["host"] == "fine.example"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_raise_the_alert_store_would_refuse_never_reaches_it_and_does_not_stop_the_other_alerts()
    {
        var (writer, recorder, alerts, open) = Harness();
        recorder.Record(Signal(new string('b', 2100) + ".example"));
        recorder.Record(Signal("good.example"));

        await writer.FlushOnceAsync(CancellationToken.None);

        alerts.ReceivedCalls().Should().ContainSingle("the message of the long host exceeds the alert's limit");
        open.Contains(EgressAlertFingerprint.TryCreate(Signal("good.example"))!).Should().BeTrue();
    }
}
