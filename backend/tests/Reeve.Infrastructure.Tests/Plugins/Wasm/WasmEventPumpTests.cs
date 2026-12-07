using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmEventPumpTests
{
    private static IWasmModule Module() => Substitute.For<IWasmModule>();

    [Fact]
    public async Task Enqueue_delivers_the_event_to_the_on_event_export()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { seen.TrySetResult((string)ci[2]); return Task.FromResult("{\"fire\":false}"); });

        await using var pump = new WasmEventPump(runtime, Module(), new WasmEventPumpOptions());
        pump.Enqueue("{\"source\":\"test\"}").Should().BeTrue();

        var delivered = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        delivered.Should().Be("{\"source\":\"test\"}");
    }

    [Fact]
    public async Task Delivery_is_serialized_second_event_waits_for_the_first()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var inFlight = 0;
        var maxObserved = 0;

        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                int now;
                lock (gate) { now = ++inFlight; maxObserved = Math.Max(maxObserved, now); }
                if ((string)ci[2] == "first") { firstEntered.TrySetResult(); await releaseFirst.Task; }
                else { secondEntered.TrySetResult(); }
                lock (gate) { inFlight--; }
                return "{}";
            });

        await using var pump = new WasmEventPump(runtime, Module(), new WasmEventPumpOptions());
        pump.Enqueue("first");
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pump.Enqueue("second");
        secondEntered.Task.IsCompleted.Should().BeFalse();
        releaseFirst.TrySetResult();
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (gate) { maxObserved.Should().Be(1); }
    }

    [Fact]
    public async Task Overflow_drops_new_events_and_counts_them()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var blockConsumer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ => { entered.TrySetResult(); await blockConsumer.Task; return "{}"; });

        await using var pump = new WasmEventPump(runtime, Module(), new WasmEventPumpOptions { Capacity = 2 });
        pump.Enqueue("a");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pump.Enqueue("b").Should().BeTrue();
        pump.Enqueue("c").Should().BeTrue();
        pump.Enqueue("d").Should().BeFalse();
        pump.Enqueue("e").Should().BeFalse();
        pump.DroppedCount.Should().Be(2);
        blockConsumer.TrySetResult();
    }

    [Fact]
    public async Task A_throwing_event_invokes_onError_and_the_pump_keeps_going()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var errors = new List<string>();
        var secondSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "bad", Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new WasmInvocationException("guest blew up"));
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "good", Arg.Any<CancellationToken>())
            .Returns(_ => { secondSeen.TrySetResult(); return Task.FromResult("{}"); });

        await using var pump = new WasmEventPump(
            runtime, Module(), new WasmEventPumpOptions(),
            onError: (ev, _) => { lock (errors) errors.Add(ev); });

        pump.Enqueue("bad");
        pump.Enqueue("good");

        await secondSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (errors) errors.Should().ContainSingle().Which.Should().Be("bad");
    }

    [Fact]
    public async Task A_slow_event_times_out_invokes_onError_and_the_pump_keeps_going()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var good = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "slow", Arg.Any<CancellationToken>())
            .Returns(async ci => { await Task.Delay(Timeout.Infinite, (CancellationToken)ci[3]); return "{}"; });
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "good", Arg.Any<CancellationToken>())
            .Returns(_ => { good.TrySetResult(); return Task.FromResult("{}"); });

        (string Ev, Exception Ex)? captured = null;
        var errored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var pump = new WasmEventPump(
            runtime, Module(),
            new WasmEventPumpOptions { PerEventTimeout = TimeSpan.FromMilliseconds(100) },
            onError: (ev, ex) => { captured = (ev, ex); errored.TrySetResult(); });

        pump.Enqueue("slow");
        await errored.Task.WaitAsync(TimeSpan.FromSeconds(5));
        captured!.Value.Ev.Should().Be("slow");
        captured.Value.Ex.Should().BeOfType<WasmInvocationException>()
            .Which.InnerException.Should().BeAssignableTo<OperationCanceledException>();

        pump.Enqueue("good");
        await good.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_event_the_guest_cancels_on_its_own_reaches_onError_as_it_was_thrown()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "self", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new OperationCanceledException("guest gave up")));

        (string Ev, Exception Ex)? captured = null;
        var errored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var pump = new WasmEventPump(
            runtime, Module(), new WasmEventPumpOptions(),
            onError: (ev, ex) => { captured = (ev, ex); errored.TrySetResult(); });

        pump.Enqueue("self");
        await errored.Task.WaitAsync(TimeSpan.FromSeconds(5));

        captured!.Value.Ev.Should().Be("self");
        captured.Value.Ex.Should().BeOfType<OperationCanceledException>().Which.Message.Should().Be("guest gave up");
    }

    [Fact]
    public async Task The_result_handler_runs_under_the_shutdown_token_not_the_per_event_timeout()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var guestToken = CancellationToken.None;
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { guestToken = (CancellationToken)ci[3]; return Task.FromResult("{}"); });
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resultTokenCancelled = true;

        await using var pump = new WasmEventPump(
            runtime, Module(),
            new WasmEventPumpOptions { PerEventTimeout = TimeSpan.FromMilliseconds(100) },
            onResult: async (_, token) =>
            {
                var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = guestToken.Register(() => timedOut.TrySetResult());
                await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                resultTokenCancelled = token.IsCancellationRequested;
                done.TrySetResult();
            });

        pump.Enqueue("x");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        resultTokenCancelled.Should().BeFalse();
    }

    [Fact]
    public async Task A_throwing_onError_does_not_kill_the_pump()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var good = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "bad", Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new WasmInvocationException("boom"));
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", "good", Arg.Any<CancellationToken>())
            .Returns(_ => { good.TrySetResult(); return Task.FromResult("{}"); });

        await using var pump = new WasmEventPump(
            runtime, Module(), new WasmEventPumpOptions(),
            onError: (_, _) => throw new InvalidOperationException("faulty error sink"));

        pump.Enqueue("bad");
        pump.Enqueue("good");
        await good.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DisposeAsync_while_an_event_is_in_flight_completes_without_routing_to_onError()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, (CancellationToken)ci[3]);
                return "{}";
            });

        var onErrorCalls = 0;
        var pump = new WasmEventPump(
            runtime, Module(), new WasmEventPumpOptions(),
            onError: (_, _) => Interlocked.Increment(ref onErrorCalls));

        pump.Enqueue("inflight");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pump.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Interlocked.CompareExchange(ref onErrorCalls, 0, 0).Should().Be(0);
    }

    [Fact]
    public async Task DisposeAsync_abandons_an_event_that_ignores_cancellation_and_reports_it()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverEnds = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return neverEnds.Task; });

        Exception? reported = null;
        var pump = new WasmEventPump(
            runtime, Module(),
            new WasmEventPumpOptions { DisposeTimeout = TimeSpan.FromMilliseconds(100) },
            onError: (_, ex) => reported = ex);

        pump.Enqueue("stuck");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await pump.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        reported.Should().BeOfType<WasmInvocationException>()
            .Which.InnerException.Should().BeOfType<TimeoutException>();
        neverEnds.TrySetResult("{}");
    }

    [Fact]
    public async Task DisposeAsync_is_idempotent()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        runtime.CallAsync(Arg.Any<IWasmModule>(), "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{}");

        var pump = new WasmEventPump(runtime, Module(), new WasmEventPumpOptions());

        await pump.DisposeAsync();
        var second = async () => await pump.DisposeAsync();
        await second.Should().NotThrowAsync();
    }
}
