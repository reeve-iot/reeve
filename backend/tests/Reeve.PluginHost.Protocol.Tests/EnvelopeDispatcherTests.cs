using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class EnvelopeDispatcherTests
{
    private static readonly PoolRequestContext Context = new("a.target", new Dictionary<string, string>());

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new();
    private readonly PoolHandlerRegistry handlers = new();

    [Fact]
    public async Task A_handler_that_answers_is_an_ok_outcome_with_the_answer_as_json()
    {
        handlers.Handle("a.target", (_, payload, _) => Task.FromResult(payload));

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{\"a\":1}"), null, CancellationToken.None);

        Encoding.UTF8.GetString(outcome.Should().BeOfType<EnvelopeOutcome.Ok>().Which.Payload.Span).Should().Be("{\"a\":1}");
    }

    [Fact]
    public async Task An_undefined_answer_is_json_null()
    {
        handlers.Handle("a.target", (_, _, _) => Task.FromResult(default(JsonElement)));

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        Encoding.UTF8.GetString(outcome.Should().BeOfType<EnvelopeOutcome.Ok>().Which.Payload.Span).Should().Be("null");
    }

    [Fact]
    public async Task A_target_nobody_registered_fails_with_target_unknown()
    {
        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.TargetUnknown);
    }

    [Fact]
    public async Task A_payload_that_is_not_json_fails_as_a_malformed_request_before_the_handler_runs()
    {
        var ran = false;
        handlers.Handle("a.target", (_, payload, _) =>
        {
            ran = true;
            return Task.FromResult(payload);
        });

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{nope"), null, CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task A_fault_of_the_handler_keeps_its_code_message_and_data_within_the_limits()
    {
        handlers.Handle("a.target", (_, _, _) => throw new PoolCallException("custom", new string('m', PoolCallLimits.MaxErrorMessageLength + 50), new Dictionary<string, string> { ["k"] = "v" }));

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        var failed = outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Subject;
        failed.Code.Should().Be("custom");
        failed.Message.Length.Should().Be(PoolCallLimits.MaxErrorMessageLength);
        failed.Data.Should().Equal(new Dictionary<string, string> { ["k"] = "v" });
    }

    [Fact]
    public async Task Any_other_exception_fails_as_handler_failed_without_its_detail()
    {
        handlers.Handle("a.target", (_, _, _) => throw new InvalidOperationException("secret detail"));

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        var failed = outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Subject;
        failed.Code.Should().Be(PoolCallCodes.HandlerFailed);
        failed.Message.Should().NotContain("secret detail");
    }

    [Fact]
    public async Task A_handler_still_running_at_its_deadline_is_cancelled_and_the_outcome_is_the_deadline()
    {
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        handlers.Handle("a.target", async (_, payload, token) =>
        {
            seen.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return payload;
        });
        var pending = Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), TimeSpan.FromSeconds(40), CancellationToken.None);

        await seen.Task;
        clock.Advance(TimeSpan.FromSeconds(41));

        (await pending).Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        (await seen.Task).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_handler_that_answers_just_after_its_deadline_still_yields_the_deadline()
    {
        handlers.Handle("a.target", async (_, payload, _) =>
        {
            clock.Advance(TimeSpan.FromSeconds(50));
            await Task.Yield();
            return payload;
        });

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), TimeSpan.FromSeconds(40), CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_deadline_that_is_not_positive_fails_without_running_the_handler()
    {
        var ran = false;
        handlers.Handle("a.target", (_, payload, _) =>
        {
            ran = true;
            return Task.FromResult(payload);
        });

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), TimeSpan.Zero, CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_a_cancellation_and_the_handler_is_cancelled()
    {
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        handlers.Handle("a.target", async (_, payload, token) =>
        {
            seen.SetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return payload;
        });
        using var cancel = new CancellationTokenSource();
        var pending = Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, cancel.Token);

        await seen.Task;
        await cancel.CancelAsync();

        await ((Func<Task>)(() => pending)).Should().ThrowAsync<OperationCanceledException>();
        (await seen.Task).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task An_answer_larger_than_one_call_fails_as_response_too_large()
    {
        handlers.Handle("a.target", (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(new string('x', PoolPayloadLimits.MaxEnvelopeBytes))));

        var outcome = await Dispatcher().RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task A_request_over_the_limit_is_refused_before_it_is_read_as_json_and_before_the_target_is_looked_up()
    {
        var oversized = new byte[PoolPayloadLimits.MaxEnvelopeBytes + 1];

        var outcome = await Dispatcher().RunAsync(new PoolRequestContext("no.such.target", new Dictionary<string, string>()), oversized, null, CancellationToken.None);

        outcome.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.RequestTooLarge);
    }

    [Fact]
    public async Task A_call_over_the_concurrency_limit_is_answered_busy_and_a_slot_that_frees_is_used_again()
    {
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handlers.Handle("a.target", (_, _, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        });
        var dispatcher = new EnvelopeDispatcher(handlers, clock, NullLogger.Instance, 1);
        var first = dispatcher.RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        await entered.Task;

        var second = await dispatcher.RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        release.SetResult(JsonSerializer.SerializeToElement(1));
        await first;
        var third = await dispatcher.RunAsync(Context, Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        second.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.Busy);
        third.Should().BeOfType<EnvelopeOutcome.Ok>();
    }

    [Fact]
    public async Task The_caller_name_beyond_the_cap_is_answered_with_the_names_full_message_while_a_known_name_is_still_admitted()
    {
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        handlers.Handle("a.target", (_, _, _) =>
        {
            entered.Release();
            return release.Task;
        });
        var dispatcher = new EnvelopeDispatcher(handlers, clock, NullLogger.Instance, 5, "limit reached", "names reached");
        var held = Enumerable.Range(0, InboundSlots.MaxCallerNames)
            .Select(index => dispatcher.RunAsync(From("silo-" + index), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None))
            .ToList();
        for (var index = 0; index < InboundSlots.MaxCallerNames; index++)
        {
            (await entered.WaitAsync(Guard)).Should().BeTrue();
        }

        var beyond = await dispatcher.RunAsync(From("silo-beyond"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        var known = dispatcher.RunAsync(From("silo-0"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        (await entered.WaitAsync(Guard)).Should().BeTrue();
        release.SetResult(JsonSerializer.SerializeToElement(1));
        await Task.WhenAll(held.Append(known));

        var failed = beyond.Should().BeOfType<EnvelopeOutcome.Failed>().Which;
        failed.Code.Should().Be(PoolCallCodes.Busy);
        failed.Message.Should().Be("names reached");
        (await known).Should().BeOfType<EnvelopeOutcome.Ok>();
    }

    [Fact]
    public async Task Every_calling_process_has_a_concurrency_budget_of_its_own_and_a_process_that_is_done_leaves_no_entry()
    {
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new SemaphoreSlim(0);
        handlers.Handle("a.target", (_, _, _) =>
        {
            entered.Release();
            return release.Task;
        });
        var dispatcher = new EnvelopeDispatcher(handlers, clock, NullLogger.Instance, 2);
        var first = dispatcher.RunAsync(From("silo-a"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        var second = dispatcher.RunAsync(From("silo-a"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        var elsewhere = dispatcher.RunAsync(From("silo-b"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        for (var index = 0; index < 3; index++)
        {
            (await entered.WaitAsync(Guard)).Should().BeTrue();
        }

        var over = await dispatcher.RunAsync(From("silo-a"), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        dispatcher.InFlightOf("silo-a").Should().Be(2);
        dispatcher.InFlightOf("silo-b").Should().Be(1);
        release.SetResult(JsonSerializer.SerializeToElement(1));
        await Task.WhenAll(first, second, elsewhere);

        over.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.Busy);
        dispatcher.TrackedCallers.Should().Be(0);
    }

    [Fact]
    public async Task A_slot_is_freed_when_the_handler_fails_is_cancelled_or_runs_out_of_time()
    {
        handlers.Handle("fails", (_, _, _) => throw new InvalidOperationException("boom"));
        handlers.Handle("waits", async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        });
        var dispatcher = new EnvelopeDispatcher(handlers, clock, NullLogger.Instance, 1);
        using var cancel = new CancellationTokenSource();

        var failed = await dispatcher.RunAsync(new PoolRequestContext("fails", Meta("silo-a")), Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        var cancelled = dispatcher.RunAsync(new PoolRequestContext("waits", Meta("silo-a")), Encoding.UTF8.GetBytes("{}"), null, cancel.Token);
        await cancel.CancelAsync();
        await ((Func<Task>)(() => cancelled)).Should().ThrowAsync<OperationCanceledException>();
        var timed = dispatcher.RunAsync(new PoolRequestContext("waits", Meta("silo-a")), Encoding.UTF8.GetBytes("{}"), TimeSpan.FromSeconds(5), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(6));
        var expired = await timed;

        failed.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.HandlerFailed);
        expired.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        dispatcher.InFlightOf("silo-a").Should().Be(0);
        dispatcher.TrackedCallers.Should().Be(0);
    }

    private static PoolRequestContext From(string caller) => new("a.target", Meta(caller));

    private static Dictionary<string, string> Meta(string caller) => new() { [PoolRequestMeta.Caller] = caller };

    private EnvelopeDispatcher Dispatcher() => new(handlers, clock, NullLogger.Instance);
}
