using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Link;

public sealed class FrameLinkTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<PoolRoute?> Routes =>
    [
        null!,
        new PoolRoute.Instance(Guid.Parse("11111111-1111-1111-1111-111111111111"), MayRepeat: true),
        new PoolRoute.Binding(Guid.Parse("22222222-2222-2222-2222-222222222222"), "replica-a"),
        new PoolRoute.Replica("replica-b"),
    ];

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_call_arrives_with_everything_it_was_made_with_and_its_answer_comes_back(PoolRoute? route)
    {
        LinkCall? seen = null;
        var pool = new ScriptedReceiver
        {
            OnCall = (call, _) =>
            {
                seen = call;
                return Task.FromResult<EnvelopeOutcome>(new EnvelopeOutcome.Ok(ScriptedReceiver.Json("{\"b\":2}")));
            },
        };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver());
        var options = new PoolCallOptions(TimeSpan.FromSeconds(7.5), "lane", "owner", PoolCallClass.Urgent, route, "work");

        var outcome = await pair.Plugin.SendAsync("host.thing", ScriptedReceiver.Json("{\"a\":1}"), options, new Dictionary<string, string> { ["subject"] = "s" }, CancellationToken.None);

        Encoding.UTF8.GetString(outcome.Should().BeOfType<EnvelopeOutcome.Ok>().Which.Payload.Span).Should().Be("{\"b\":2}");
        seen!.Context.Target.Should().Be("host.thing");
        seen.Context.Meta.Should().Equal(new Dictionary<string, string> { ["subject"] = "s" });
        Encoding.UTF8.GetString(seen.Payload.Span).Should().Be("{\"a\":1}");
        seen.Options.Should().Be(options);
    }

    [Fact]
    public async Task A_refusal_comes_back_with_its_code_its_text_and_its_data()
    {
        var pool = new ScriptedReceiver { OnCall = (_, _) => throw new PoolCallException("permission_denied", "not allowed", new Dictionary<string, string> { ["permission"] = "devices.read" }) };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver());

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallEmptyAsync(pair.Plugin));

        failure.Code.Should().Be("permission_denied");
        failure.Message.Should().Be("not allowed");
        failure.Data.Should().Equal(new Dictionary<string, string> { ["permission"] = "devices.read" });
    }

    [Fact]
    public async Task A_receiver_that_throws_fails_the_call_without_telling_the_other_side_why()
    {
        var pool = new ScriptedReceiver { OnCall = (_, _) => throw new InvalidOperationException("inner detail") };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver());

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallEmptyAsync(pair.Plugin));

        failure.Code.Should().Be(PoolCallCodes.HandlerFailed);
        failure.Message.Should().NotContain("inner detail");
        pair.PoolLogs.Entries.Should().ContainSingle(entry => entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task Both_sides_call_each_other_at_the_same_time()
    {
        LinkPair? pair = null;
        var pool = new ScriptedReceiver { OnCall = async (call, token) => await pair!.Pool.SendAsync("plugin.back", call.Payload, default, null, token) };
        await using var started = await LinkPair.StartAsync(pool, new ScriptedReceiver());
        pair = started;

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 200).Select(number =>
            started.Plugin.SendAsync("host.forth", ScriptedReceiver.Json($"{number}"), default, null, CancellationToken.None)));

        outcomes.Select(outcome => Encoding.UTF8.GetString(((EnvelopeOutcome.Ok)outcome).Payload.Span)).Should().Equal(Enumerable.Range(0, 200).Select(number => $"{number}"));
    }

    [Fact]
    public async Task Messages_and_calls_reach_the_other_side_in_the_order_they_were_sent()
    {
        var order = new ConcurrentQueue<string>();
        var plugin = new ScriptedReceiver
        {
            OnPost = (_, payload) => order.Enqueue(Encoding.UTF8.GetString(payload.Span)),
            OnCall = (call, _) =>
            {
                order.Enqueue(Encoding.UTF8.GetString(call.Payload.Span));
                return Task.FromResult<EnvelopeOutcome>(new EnvelopeOutcome.Ok(call.Payload));
            },
        };
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), plugin);

        var calls = new List<Task>();
        for (var number = 0; number < 100; number += 2)
        {
            pair.Pool.Post("library.feed", ScriptedReceiver.Json($"{number}"));
            calls.Add(pair.Pool.SendAsync("plugin.call", ScriptedReceiver.Json($"{number + 1}"), default, null, CancellationToken.None));
        }

        await Task.WhenAll(calls);
        order.Should().Equal(Enumerable.Range(0, 100).Select(number => $"{number}"));
    }

    [Fact]
    public async Task A_message_that_fails_is_logged_and_the_link_goes_on()
    {
        var plugin = new ScriptedReceiver { OnPost = (_, _) => throw new InvalidOperationException("refused") };
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), plugin);

        pair.Pool.Post("library.feed", ScriptedReceiver.Json("{}"));
        await CallEmptyAsync(pair.Pool);

        pair.PluginLogs.Entries.Should().ContainSingle(entry => entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task Cancelling_a_call_cancels_it_on_the_other_side()
    {
        var entered = NewSignal();
        var cancelled = NewSignal();
        var plugin = new ScriptedReceiver { OnCall = (_, token) => HangAsync(entered, cancelled, token) };
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), plugin);
        using var caller = new CancellationTokenSource();

        var call = CallEmptyAsync(pair.Pool, default, caller.Token);
        await entered.Task.WaitAsync(HangGuard);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await cancelled.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_call_the_other_side_never_answers_ends_after_its_deadline_and_is_cancelled_there()
    {
        var entered = NewSignal();
        var cancelled = NewSignal();
        var plugin = new ScriptedReceiver { OnCall = (_, token) => HangAsync(entered, cancelled, token) };
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), plugin);
        var deadline = TimeSpan.FromSeconds(3);

        var call = CallEmptyAsync(pair.Pool, new PoolCallOptions(deadline));
        await entered.Task.WaitAsync(HangGuard);
        pair.Time.Advance(deadline);
        call.IsCompleted.Should().BeFalse();
        pair.Time.Advance(FrameLink.AnswerMargin);

        (await Assert.ThrowsAsync<PoolCallException>(() => call)).Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        await cancelled.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_end_of_one_side_fails_open_calls_cancels_served_ones_and_refuses_later_ones()
    {
        var entered = NewSignal();
        var cancelled = NewSignal();
        var pool = new ScriptedReceiver { OnCall = (_, token) => HangAsync(entered, cancelled, token) };
        var pluginEntered = NewSignal();
        var plugin = new ScriptedReceiver { OnCall = (_, token) => HangAsync(pluginEntered, NewSignal(), token) };
        await using var pair = await LinkPair.StartAsync(pool, plugin);

        _ = pair.Plugin.SendAsync("host.thing", ScriptedReceiver.Json("{}"), default, null, CancellationToken.None);
        var open = CallEmptyAsync(pair.Pool);
        await entered.Task.WaitAsync(HangGuard);
        await pluginEntered.Task.WaitAsync(HangGuard);
        pair.Plugin.Dispose();
        await pair.PoolRun.WaitAsync(HangGuard);

        (await Assert.ThrowsAsync<PoolCallException>(() => open)).Code.Should().Be(PoolCallCodes.SessionEnded);
        (await Assert.ThrowsAsync<PoolCallException>(() => CallEmptyAsync(pair.Pool))).Code.Should().Be(PoolCallCodes.SessionEnded);
        await cancelled.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Closing_sends_what_was_waiting_before_the_link_ends()
    {
        var received = 0;
        var pool = new ScriptedReceiver { OnPost = (_, _) => received++ };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver());

        for (var number = 0; number < 1000; number++)
        {
            pair.Plugin.Post("pool.log", new byte[1000]);
        }

        pair.Plugin.Close();
        await pair.PoolRun.WaitAsync(HangGuard);

        received.Should().Be(1000);
    }

    [Fact]
    public async Task A_side_that_does_not_read_ends_the_link_instead_of_filling_the_memory()
    {
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), new ScriptedReceiver(), runPlugin: false);

        for (var sent = 0; sent <= LinkFrame.MaxBytes; sent += 8 << 20)
        {
            pair.Pool.Post("library.feed", new byte[8 << 20]);
        }

        await pair.PoolRun.WaitAsync(HangGuard);
        pair.PoolLogs.Entries.Should().ContainSingle(entry => entry.Message.Contains("does not read"));
    }

    [Fact]
    public async Task A_frame_that_claims_too_many_bytes_ends_the_link()
    {
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), new ScriptedReceiver(), runPlugin: false);
        var lengths = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(lengths, int.MaxValue);

        await pair.PluginStream.WriteAsync(lengths);

        await pair.PoolRun.WaitAsync(HangGuard);
        pair.PoolLogs.Entries.Should().ContainSingle(entry => entry.Exception is InvalidDataException);
    }

    [Fact]
    public async Task A_plugin_with_too_many_open_calls_is_refused_while_answers_and_cancellations_still_arrive()
    {
        var entered = new SemaphoreSlim(0);
        var cancelled = NewSignal();
        var release = NewSignal();
        var pool = new ScriptedReceiver
        {
            OnCall = async (call, token) =>
            {
                entered.Release();
                token.UnsafeRegister(_ => cancelled.TrySetResult(), null);
                await release.Task.WaitAsync(token);
                return new EnvelopeOutcome.Ok(call.Payload);
            },
        };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver(), limits: LinkLimits.OfPlugin with { Calls = 2 });
        using var caller = new CancellationTokenSource();
        var kept = CallEmptyAsync(pair.Plugin);
        var givenUp = CallEmptyAsync(pair.Plugin, default, caller.Token);
        (await entered.WaitAsync(HangGuard) && await entered.WaitAsync(HangGuard)).Should().BeTrue();

        (await RefusedAsync(CallEmptyAsync(pair.Plugin))).Should().Be(PoolCallCodes.Busy);
        await CallEmptyAsync(pair.Pool).WaitAsync(HangGuard);
        await caller.CancelAsync();
        await cancelled.Task.WaitAsync(HangGuard);
        release.SetResult();

        await kept.WaitAsync(HangGuard);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => givenUp);
        await CallEmptyAsync(pair.Plugin).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Open_calls_that_hold_too_many_bytes_are_refused()
    {
        var release = NewSignal();
        var pool = new ScriptedReceiver
        {
            OnCall = async (call, token) =>
            {
                await release.Task.WaitAsync(token);
                return new EnvelopeOutcome.Ok(ScriptedReceiver.Json("{}"));
            },
        };
        await using var pair = await LinkPair.StartAsync(pool, new ScriptedReceiver(), limits: LinkLimits.OfPlugin with { CallBytes = 1500 });

        var open = SendBytesAsync(pair.Plugin, 1000);
        var refused = await SendBytesAsync(pair.Plugin, 1000).WaitAsync(HangGuard);
        release.SetResult();

        refused.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.Busy);
        (await open.WaitAsync(HangGuard)).Should().BeOfType<EnvelopeOutcome.Ok>();
        (await SendBytesAsync(pair.Plugin, 1000).WaitAsync(HangGuard)).Should().BeOfType<EnvelopeOutcome.Ok>();
    }

    [Theory]
    [InlineData(1001, 10)]
    [InlineData(10, 1001)]
    public async Task A_frame_of_the_plugin_above_the_limit_ends_the_link_before_it_is_read(int header, int payload)
    {
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), new ScriptedReceiver(), runPlugin: false, new LinkLimits(1000, 1000, 10, 10_000));
        var lengths = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(lengths, header);
        BinaryPrimitives.WriteInt32LittleEndian(lengths.AsSpan(4), payload);

        await pair.PluginStream.WriteAsync(lengths);

        await pair.PoolRun.WaitAsync(HangGuard);
        pair.PoolLogs.Entries.Should().ContainSingle(entry => entry.Exception is InvalidDataException);
    }

    [Fact]
    public async Task A_request_above_the_size_of_a_call_is_refused_and_the_link_goes_on()
    {
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), new ScriptedReceiver());

        var refused = await SendBytesAsync(pair.Plugin, PoolPayloadLimits.MaxEnvelopeBytes + 1).WaitAsync(HangGuard);

        refused.Should().BeOfType<EnvelopeOutcome.Failed>().Which.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        (await SendBytesAsync(pair.Plugin, PoolPayloadLimits.MaxEnvelopeBytes).WaitAsync(HangGuard)).Should().BeOfType<EnvelopeOutcome.Ok>();
    }

    [Fact]
    public async Task A_loop_that_logs_does_not_end_a_link_that_is_not_read()
    {
        await using var pair = await LinkPair.StartAsync(new ScriptedReceiver(), new ScriptedReceiver(), runPlugin: false);
        using var logs = new LinkedLoggerFactory();
        logs.Use(pair.Pool, LogLevel.Information);
        var logger = logs.CreateLogger("Reeve.Native");
        var text = new string('x', 100_000);

        for (var line = 0; line <= LinkFrame.MaxBytes / LogWindow.TextLength; line++)
        {
            logger.LogInformation("{Text}", text);
        }

        pair.Pool.HasEnded.Should().BeFalse();
    }

    [Fact]
    public void A_link_that_ends_while_it_carries_its_own_log_ends_once()
    {
        using var logs = new LinkedLoggerFactory();
        using var link = new FrameLink(Stream.Null, new ScriptedReceiver(), TimeProvider.System, logs.CreateLogger("Reeve.Native"));
        logs.Use(link, LogLevel.Information);

        for (var sent = 0; sent <= LinkFrame.MaxBytes; sent += 8 << 20)
        {
            link.Post("pool.other", new byte[8 << 20]);
        }

        link.HasEnded.Should().BeTrue();
    }

    private static Task<EnvelopeOutcome> SendBytesAsync(FrameLink link, int bytes) =>
        link.SendAsync("host.thing", new byte[bytes], default, null, CancellationToken.None);

    private static async Task<string> RefusedAsync(Task call) =>
        (await Assert.ThrowsAsync<PoolCallException>(() => call.WaitAsync(HangGuard))).Code;

    private static Task<PoolEmpty> CallEmptyAsync(FrameLink link, PoolCallOptions options = default, CancellationToken cancellationToken = default) =>
        link.CallAsync("some.target", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, options, cancellationToken);

    private static async Task<EnvelopeOutcome> HangAsync(TaskCompletionSource entered, TaskCompletionSource cancelled, CancellationToken cancellationToken)
    {
        entered.SetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        finally
        {
            cancelled.SetResult();
        }

        throw new InvalidOperationException("The call was never cancelled.");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
