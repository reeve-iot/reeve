using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Workloads;
using System.Threading.Channels;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class UnloadRecheckTests
{
    [Fact]
    public async Task Collection_at_ten_minutes_logs_once_at_information_and_stops_checking()
    {
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger<UnloadRecheckTests>();
        var holder = new Holder();
        var weak = Track(holder);
        var scheduled = Channel.CreateUnbounded<int>();
        var recheck = UnloadRecheck.RunAsync(weak, "plugin", logger, CancellationToken.None, clock,
            "matter", "instance", UnloadRecheck.DefaultSchedule,
            index => scheduled.Writer.TryWrite(index));

        (await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(0);
        clock.Advance(TimeSpan.FromMinutes(1));
        (await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
        holder.Target = null;
        clock.Advance(TimeSpan.FromMinutes(9));
        await recheck.WaitAsync(TimeSpan.FromSeconds(5));

        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
        logger.Entries[0].Message.Should().Contain("600s");
    }

    [Fact]
    public async Task Context_alive_at_final_check_warns_and_increments_retained_metric()
    {
        using var listener = new MeterListener();
        var pluginType = "matter-test-" + Guid.NewGuid().ToString("N");
        long retained = 0;
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "reeve_plugin_alc_retained_total")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Name == "reeve_plugin_alc_retained_total"
                && tags.ToArray().Any(tag => tag.Key == "plugin_type" && Equals(tag.Value, pluginType)))
                Interlocked.Add(ref retained, measurement);
        });
        listener.Start();
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger<UnloadRecheckTests>();
        var held = new object();
        var scheduled = Channel.CreateUnbounded<int>();
        var recheck = UnloadRecheck.RunAsync(new WeakReference(held), "plugin", logger,
            CancellationToken.None, clock, pluginType, "instance", UnloadRecheck.DefaultSchedule,
            index => scheduled.Writer.TryWrite(index));

        (await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(0);
        clock.Advance(TimeSpan.FromMinutes(1));
        (await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
        clock.Advance(TimeSpan.FromMinutes(9));
        (await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);
        clock.Advance(TimeSpan.FromMinutes(50));
        await recheck.WaitAsync(TimeSpan.FromSeconds(5));

        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        retained.Should().Be(1);
        GC.KeepAlive(held);
    }

    [Fact]
    public void Kept_by_design_context_logs_information_without_scheduling_a_recheck()
    {
        var logger = new RecordingLogger<UnloadRecheckTests>();
        UnloadRecheck.Schedule(new WeakReference(new object()), "factory", logger,
            CancellationToken.None, TimeProvider.System, keptByDesign: true);

        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
        logger.Entries[0].Message.Should().Contain("by design");
    }

    [Fact]
    public async Task Host_stopping_cancels_pending_recheck_without_logging()
    {
        var logger = new RecordingLogger<UnloadRecheckTests>();
        using var stopping = new CancellationTokenSource();
        var recheck = UnloadRecheck.RunAsync(new WeakReference(new object()), "plugin", logger,
            stopping.Token, TimeProvider.System, "matter", "instance", [TimeSpan.FromHours(1)]);

        stopping.Cancel();
        await recheck;

        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recheck_due_beside_one_whose_context_is_already_gone_still_gets_its_own_collection()
    {
        var clock = new FakeTimeProvider();
        var logger = new RecordingLogger<UnloadRecheckTests>();
        var gone = WeaklyHeld();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        gone.IsAlive.Should().BeFalse("the first re-check starts with nothing left to collect");
        var pending = WeaklyHeld();
        TimeSpan[] schedule = [TimeSpan.FromMinutes(1)];
        var first = UnloadRecheck.RunAsync(gone, "gone", logger, CancellationToken.None, clock, "matter", "instance", schedule);
        var second = UnloadRecheck.RunAsync(pending, "pending", logger, CancellationToken.None, clock, "matter", "instance", schedule);

        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning,
            "a collection that never ran for the second re-check would report its context as retained");
        logger.Entries.Should().Contain(entry => entry.Message.Contains("pending") && entry.Message.Contains("Collected: True"));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference WeaklyHeld() => new(new object());

    // The target is created in a frame of its own so that no temporary of the test method keeps it reachable.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference Track(Holder holder)
    {
        holder.Target = new object();
        return new WeakReference(holder.Target);
    }

    private sealed class Holder
    {
        public object? Target { get; set; }
    }
}
