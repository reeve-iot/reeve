using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionCallTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_call_returns_the_handlers_answer()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();

        var answer = await pair.A.CallAsync("echo", Json("{\"a\":1}"));

        answer.GetProperty("a").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Each_side_can_call_the_other()
    {
        await using var pair = new SessionPair();
        pair.A.Handle("name", (_, _, _) => Task.FromResult(Json("\"a\"")));
        pair.B.Handle("name", (_, _, _) => Task.FromResult(Json("\"b\"")));
        await pair.StartAsync();

        var fromB = await pair.A.CallAsync("name", Json("null"));
        var fromA = await pair.B.CallAsync("name", Json("null"));

        fromB.GetString().Should().Be("b");
        fromA.GetString().Should().Be("a");
    }

    [Fact]
    public async Task A_handler_can_call_back_before_it_answers()
    {
        await using var pair = new SessionPair();
        pair.A.Handle("inner", (_, _, _) => Task.FromResult(Json("20")));
        pair.B.Handle("outer", async (_, payload, cancellationToken) =>
        {
            var inner = await pair.B.CallAsync("inner", payload, cancellationToken: cancellationToken);
            return Json((inner.GetInt32() + 1).ToString());
        });
        await pair.StartAsync();

        var answer = await pair.A.CallAsync("outer", Json("null"));

        answer.GetInt32().Should().Be(21);
    }

    [Fact]
    public async Task An_unknown_target_fails_with_target_unknown()
    {
        await using var pair = new SessionPair();
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("missing", Json("null"));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.TargetUnknown);
    }

    [Fact]
    public async Task A_failing_handler_answers_handler_failed_without_its_text()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("fail", (_, _, _) => throw new InvalidOperationException("secret detail"));
        pair.B.Handle("ok", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();

        var failing = () => pair.A.CallAsync("fail", Json("null"));

        var thrown = (await failing.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().Be(PoolCallCodes.HandlerFailed);
        thrown.Message.Should().NotContain("secret detail");
        (await pair.A.CallAsync("ok", Json("1"))).GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_handler_can_choose_its_error_code()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("lookup", (_, _, _) => throw new PoolCallException("not_found", "No such thing."));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("lookup", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().Be("not_found");
        thrown.Message.Should().Be("No such thing.");
    }

    [Fact]
    public async Task Cancelling_the_caller_cancels_the_handler()
    {
        await using var pair = new SessionPair();
        var started = NewSignal();
        var handlerCancelled = NewSignal();
        pair.B.Handle("wait", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => handlerCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        await pair.StartAsync();
        using var cancellation = new CancellationTokenSource();

        var call = pair.A.CallAsync("wait", Json("null"), cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(HangGuard);
        await cancellation.CancelAsync();
        await handlerCancelled.Task.WaitAsync(HangGuard);

        var awaiting = () => call.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_call_fails_at_its_deadline_and_cancels_the_handler()
    {
        await using var pair = new SessionPair();
        var started = NewSignal();
        var handlerCancelled = NewSignal();
        pair.B.Handle("wait", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => handlerCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        await pair.StartAsync();

        var call = pair.A.CallAsync("wait", Json("null"), deadline: TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(HangGuard);
        pair.TimeA.Advance(TimeSpan.FromSeconds(2));
        await handlerCancelled.Task.WaitAsync(HangGuard);

        var awaiting = () => call.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task The_callee_enforces_the_deadline_it_was_given()
    {
        await using var pair = new SessionPair();
        var started = NewSignal();
        var handlerCancelled = NewSignal();
        pair.B.Handle("wait", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => handlerCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        await pair.StartAsync();

        var call = pair.A.CallAsync("wait", Json("null"), deadline: TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(HangGuard);
        pair.TimeB.Advance(TimeSpan.FromSeconds(2));
        await handlerCancelled.Task.WaitAsync(HangGuard);

        var awaiting = () => call.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_request_over_the_inbound_limit_is_answered_busy()
    {
        await using var pair = new SessionPair(new PoolSessionOptions { MaxConcurrentInbound = 2 });
        var release = NewSignal();
        var bothStarted = NewSignal();
        var running = 0;
        pair.B.Handle("park", async (_, payload, _) =>
        {
            if (Interlocked.Increment(ref running) == 2)
            {
                bothStarted.TrySetResult();
            }

            await release.Task;
            return payload;
        });
        await pair.StartAsync();

        var first = pair.A.CallAsync("park", Json("1"));
        var second = pair.A.CallAsync("park", Json("2"));
        await bothStarted.Task.WaitAsync(HangGuard);
        var third = () => pair.A.CallAsync("park", Json("3"));

        (await third.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.Busy);
        release.SetResult();
        (await first.WaitAsync(HangGuard)).GetInt32().Should().Be(1);
        (await second.WaitAsync(HangGuard)).GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Meta_reaches_the_handler()
    {
        await using var pair = new SessionPair();
        IReadOnlyDictionary<string, string>? seen = null;
        pair.B.Handle("meta", (context, payload, _) =>
        {
            seen = context.Meta;
            return Task.FromResult(payload);
        });
        await pair.StartAsync();

        await pair.A.CallAsync("meta", Json("1"), meta: new Dictionary<string, string> { ["depth"] = "2" });

        seen.Should().NotBeNull();
        seen!["depth"].Should().Be("2");
    }

    [Fact]
    public async Task A_typed_call_round_trips()
    {
        await using var pair = new SessionPair();
        pair.B.Handle(
            "greet",
            SessionTestJson.Default.Greeting,
            SessionTestJson.Default.Greeting,
            (request, _, _) => Task.FromResult(new Greeting("Hello " + request.Name)));
        await pair.StartAsync();

        var answer = await pair.A.CallAsync("greet", new Greeting("Ada"), SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting);

        answer.Name.Should().Be("Hello Ada");
    }

    [Fact]
    public async Task A_call_on_a_session_that_is_not_running_fails()
    {
        await using var pair = new SessionPair();

        var call = () => pair.A.CallAsync("anything", Json("null"));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task Registering_a_target_twice_is_refused()
    {
        await using var pair = new SessionPair();
        pair.A.Handle("once", (_, payload, _) => Task.FromResult(payload));

        var again = () => pair.A.Handle("once", (_, payload, _) => Task.FromResult(payload));

        again.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Registering_a_target_after_the_session_started_is_refused()
    {
        await using var pair = new SessionPair();
        await pair.StartAsync();

        var late = () => pair.A.Handle("late", (_, payload, _) => Task.FromResult(payload));

        late.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task A_call_waiting_to_write_fails_with_session_ended_when_the_session_ends()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        var held = pair.GateA.HoldNextWrite();
        var first = pair.A.CallAsync("echo", Json("1"));
        await held.WaitAsync(HangGuard);
        var queued = pair.A.CallAsync("echo", Json("2"));

        await pair.StopAAsync();

        var awaiting = () => queued.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        pair.GateA.ReleaseHeldWrite();
        var firstAwaiting = () => first.WaitAsync(HangGuard);
        (await firstAwaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_call_cancelled_before_its_request_is_written_never_reaches_the_handler()
    {
        await using var pair = new SessionPair();
        var neverInvoked = true;
        pair.B.Handle("never", (_, payload, _) =>
        {
            neverInvoked = false;
            return Task.FromResult(payload);
        });
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        var held = pair.GateA.HoldNextWrite();
        var first = pair.A.CallAsync("echo", Json("1"));
        await held.WaitAsync(HangGuard);
        using var cancellation = new CancellationTokenSource();
        var queued = pair.A.CallAsync("never", Json("2"), cancellationToken: cancellation.Token);

        await cancellation.CancelAsync();

        var awaiting = () => queued.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        pair.GateA.ReleaseHeldWrite();
        (await first.WaitAsync(HangGuard)).GetInt32().Should().Be(1);
        (await pair.A.CallAsync("echo", Json("3"))).GetInt32().Should().Be(3);
        neverInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task A_call_waiting_to_write_fails_at_its_deadline()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        var held = pair.GateA.HoldNextWrite();
        var first = pair.A.CallAsync("echo", Json("1"));
        await held.WaitAsync(HangGuard);
        var queued = pair.A.CallAsync("echo", Json("2"), deadline: TimeSpan.FromSeconds(2));

        pair.TimeA.Advance(TimeSpan.FromSeconds(2));

        var awaiting = () => queued.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        pair.GateA.ReleaseHeldWrite();
        (await first.WaitAsync(HangGuard)).GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task An_answer_too_large_for_a_frame_fails_the_call_with_response_too_large()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("large", (_, _, _) => Task.FromResult(Json("\"" + new string('x', PoolFrameCodec.MaxFrameBytes) + "\"")));
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();

        var large = () => pair.A.CallAsync("large", Json("null")).WaitAsync(HangGuard);

        (await large.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
        (await pair.A.CallAsync("echo", Json("1"))).GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_typed_call_fails_as_malformed_response_when_the_answer_does_not_fit_the_type()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("text", (_, _, _) => Task.FromResult(Json("\"text\"")));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("text", new Greeting("a"), SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task A_typed_handler_answers_malformed_request_for_a_payload_that_does_not_fit_the_type()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("greet", SessionTestJson.Default.Greeting, SessionTestJson.Default.Greeting, (request, _, _) => Task.FromResult(request));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("greet", Json("5"));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
    }

    [Theory]
    [InlineData("""{"instanceId":"0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68","entityType":"device"}""")]
    [InlineData("""{"instanceId":"0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68","action":null,"entityType":"device"}""")]
    public async Task A_request_without_a_member_its_record_requires_is_refused_as_malformed(string payload)
    {
        await using var pair = new SessionPair();
        var invoked = 0;
        pair.B.Handle("audit", Protocol.Plugins.PoolPluginJson.Default.AuditRequest, Protocol.Plugins.PoolPluginJson.Default.AuditRequest, (request, _, _) =>
        {
            Interlocked.Increment(ref invoked);
            return Task.FromResult(request);
        });
        await pair.StartAsync();

        var call = async () =>
        {
            try
            {
                return await pair.A.CallAsync("audit", Json(payload)).WaitAsync(HangGuard);
            }
            catch (TimeoutException)
            {
                throw new Xunit.Sdk.XunitException("The malformed request was not answered within 60 seconds.");
            }
        };

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        invoked.Should().Be(0);
    }

    [Fact]
    public async Task A_handler_answering_a_record_with_a_null_in_a_required_member_fails_as_malformed_response_without_the_value()
    {
        await using var pair = new SessionPair();
        var valid = new Protocol.Plugins.CacheSetRequest(Guid.NewGuid(), "k", "v", null);
        pair.B.Handle(
            "answer",
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest,
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest,
            (request, _, _) => Task.FromResult(request with { Key = null!, Value = "recognisable-value" }));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync(
            "answer",
            valid,
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest,
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest);

        var thrown = (await call.Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which;
        thrown.Code.Should().Be(PoolCallCodes.MalformedResponse);
        thrown.Message.Should().Contain("CacheSetRequest").And.Contain("'key'").And.NotContain("recognisable-value");
    }

    [Fact]
    public async Task A_call_whose_request_has_a_null_in_a_required_member_fails_as_malformed_request_without_the_value_and_sends_nothing()
    {
        await using var pair = new SessionPair();
        var invoked = 0;
        pair.B.Handle("answer", (_, payload, _) =>
        {
            Interlocked.Increment(ref invoked);
            return Task.FromResult(payload);
        });
        await pair.StartAsync();
        var request = new Protocol.Plugins.CacheSetRequest(Guid.NewGuid(), null!, "recognisable-value", null);

        var call = () => pair.A.CallAsync(
            "answer",
            request,
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest,
            Protocol.Plugins.PoolPluginJson.Default.CacheSetRequest);

        var thrown = (await call.Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which;
        thrown.Code.Should().Be(PoolCallCodes.MalformedRequest);
        thrown.Message.Should().Contain("CacheSetRequest").And.Contain("'key'").And.NotContain("recognisable-value");
        invoked.Should().Be(0);
    }

    [Fact]
    public async Task A_finished_handlers_inbound_slot_is_free_before_its_response_is_written()
    {
        var guard = TimeSpan.FromSeconds(60);
        await using var streams = new DuplexStreams();
        var gate = new GatedStream(streams.BOutput);
        var options = new PoolSessionOptions { MaxConcurrentInbound = 1 };
        var a = new PoolSession(streams.AInput, streams.AOutput, options, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var b = new PoolSession(streams.BInput, gate, options, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstMayReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        var released = false;
        b.Handle("work", async (_, payload, _) =>
        {
            if (Interlocked.Increment(ref entries) == 1)
            {
                firstEntered.SetResult();
                await firstMayReturn.Task;
            }
            else
            {
                secondEntered.SetResult();
            }

            return payload;
        });
        using var shutdown = new CancellationTokenSource();
        var runA = a.RunAsync(shutdown.Token);
        var runB = b.RunAsync(shutdown.Token);
        try
        {
            var first = a.CallAsync("work", Json("1"));
            await firstEntered.Task.WaitAsync(guard);
            var responseHeld = gate.HoldNextWrite();
            firstMayReturn.SetResult();
            await responseHeld.WaitAsync(guard);

            var second = a.CallAsync("work", Json("2"));
            try
            {
                await secondEntered.Task.WaitAsync(guard);
            }
            catch (TimeoutException)
            {
                throw new Xunit.Sdk.XunitException("The second request did not reach its handler within 60 seconds while the first response was still being written.");
            }

            released = true;
            gate.ReleaseHeldWrite();
            (await first.WaitAsync(guard)).GetInt32().Should().Be(1);
            (await second.WaitAsync(guard)).GetInt32().Should().Be(2);
        }
        finally
        {
            if (!released && gate.IsHolding)
            {
                gate.ReleaseHeldWrite();
            }

            await shutdown.CancelAsync();
            await runA.WaitAsync(guard);
            await runB.WaitAsync(guard);
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_error_message_longer_than_the_cap_is_cut_and_still_delivered()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("long", (_, _, _) => throw new PoolCallException("x", new string('m', 2_000_000)));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("long", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().Be("x");
        thrown.Message.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task An_error_message_cut_inside_a_surrogate_pair_keeps_valid_text()
    {
        await using var pair = new SessionPair();
        var message = new string('m', PoolCallLimits.MaxErrorMessageLength - 1) + "\U0001F600" + "tail";
        pair.B.Handle("long", (_, _, _) => throw new PoolCallException("x", message));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("long", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Message.Should().Be(new string('m', PoolCallLimits.MaxErrorMessageLength - 1));
    }

    [Fact]
    public async Task Error_data_reaches_the_caller()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("fail", (_, _, _) => throw new PoolCallException("x", "m", new Dictionary<string, string> { ["k"] = "v" }));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("fail", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().Be("x");
        thrown.Data["k"].Should().Be("v");
    }

    [Fact]
    public async Task Error_data_beyond_the_limits_is_dropped_or_cut()
    {
        await using var pair = new SessionPair();
        var data = Enumerable.Range(0, 10).ToDictionary(index => $"k{index}", index => index == 0 ? new string('v', 600) : "v");
        pair.B.Handle("fail", (_, _, _) => throw new PoolCallException("x", "m", data));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("fail", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Data.Should().HaveCount(PoolCallLimits.MaxErrorDataEntries);
        thrown.Data.Values.Should().OnlyContain(value => value.Length <= PoolCallLimits.MaxErrorDataValueLength);
    }

    [Fact]
    public async Task An_error_data_value_cut_inside_a_surrogate_pair_keeps_valid_text()
    {
        await using var pair = new SessionPair();
        var value = new string('v', PoolCallLimits.MaxErrorDataValueLength - 1) + "\U0001F600" + "tail";
        pair.B.Handle("fail", (_, _, _) => throw new PoolCallException("x", "m", new Dictionary<string, string> { ["k"] = value }));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("fail", Json("null"));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Data["k"].Should().Be(new string('v', PoolCallLimits.MaxErrorDataValueLength - 1));
    }

    [Fact]
    public async Task A_failure_without_data_has_empty_data()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("fail", (_, _, _) => throw new PoolCallException("x", "m"));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("fail", Json("null"));

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_larger_than_a_frame_fails_that_call_with_request_too_large_and_keeps_the_session()
    {
        await using var pair = new SessionPair();
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();

        var large = () => pair.A.CallAsync("echo", Json("\"" + new string('x', PoolFrameCodec.MaxFrameBytes) + "\"")).WaitAsync(HangGuard);

        var thrown = (await large.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        thrown.Message.Should().Be($"The request does not fit into a frame of {PoolFrameCodec.MaxFrameBytes} bytes.");
        (await pair.A.CallAsync("echo", Json("1"))).GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task The_largest_request_that_fits_a_frame_is_sent_and_one_byte_more_is_refused(int excess, bool fits)
    {
        await using var pair = new SessionPair();
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        var empty = PoolProtocolJson.ToFrame(PoolFrameKind.Request, new PoolRequest(1, "echo", Json("\"\""), null, null), PoolProtocolJson.Default.PoolRequest);
        var fill = PoolFrameCodec.MaxFrameBytes - (empty.Payload.Length + 1) + excess;

        var call = () => pair.A.CallAsync("echo", Json("\"" + new string('x', fill) + "\"")).WaitAsync(HangGuard);

        if (fits)
        {
            (await call()).GetString()!.Length.Should().Be(fill);
        }
        else
        {
            (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        }
    }

    [Fact]
    public async Task An_error_data_key_and_code_from_a_handler_are_cut()
    {
        await using var pair = new SessionPair();
        var key = new string('k', PoolCallLimits.MaxErrorDataKeyLength + 50);
        pair.B.Handle("fail", (_, _, _) => throw new PoolCallException(new string('c', PoolCallLimits.MaxErrorCodeLength + 50), "m", new Dictionary<string, string> { [key] = "v" }));
        await pair.StartAsync();

        var call = () => pair.A.CallAsync("fail", Json("null"));

        var thrown = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        thrown.Code.Should().HaveLength(PoolCallLimits.MaxErrorCodeLength);
        thrown.Data.Keys.Should().ContainSingle().Which.Should().HaveLength(PoolCallLimits.MaxErrorDataKeyLength);
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed record Greeting(string Name);

[JsonSerializable(typeof(Greeting))]
internal sealed partial class SessionTestJson : JsonSerializerContext;
