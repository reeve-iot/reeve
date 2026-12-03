using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionReceivedErrorTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Error_data_from_a_peer_is_limited_to_eight_entries()
    {
        var data = Enumerable.Range(0, 10).ToDictionary(index => $"k{index}", _ => (string?)"v");

        var thrown = await FailureAsync("x", "m", data);

        thrown.Data.Should().HaveCount(PoolCallLimits.MaxErrorDataEntries);
    }

    [Fact]
    public async Task An_error_data_value_from_a_peer_is_cut_without_splitting_a_surrogate_pair()
    {
        var value = new string('v', PoolCallLimits.MaxErrorDataValueLength - 1) + "\U0001F600" + "tail";

        var thrown = await FailureAsync("x", "m", new Dictionary<string, string?> { ["long"] = new string('v', 600), ["pair"] = value });

        thrown.Data["long"].Should().HaveLength(PoolCallLimits.MaxErrorDataValueLength);
        thrown.Data["pair"].Should().Be(new string('v', PoolCallLimits.MaxErrorDataValueLength - 1));
    }

    [Fact]
    public async Task An_error_data_key_from_a_peer_is_cut_and_the_first_of_two_colliding_keys_wins()
    {
        var prefix = new string('k', PoolCallLimits.MaxErrorDataKeyLength);

        var thrown = await FailureAsync("x", "m", new Dictionary<string, string?> { [prefix + "a"] = "first", [prefix + "b"] = "second" });

        thrown.Data.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>(prefix, "first"));
    }

    [Fact]
    public async Task A_null_error_data_value_from_a_peer_is_dropped()
    {
        var thrown = await FailureAsync("x", "m", new Dictionary<string, string?> { ["null"] = null, ["kept"] = "v" });

        thrown.Data.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("kept", "v"));
    }

    [Fact]
    public async Task An_error_message_from_a_peer_is_cut()
    {
        var thrown = await FailureAsync("x", new string('m', PoolCallLimits.MaxErrorMessageLength + 100), null);

        thrown.Message.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task An_error_message_from_a_peer_cut_inside_a_surrogate_pair_keeps_valid_text()
    {
        var message = new string('m', PoolCallLimits.MaxErrorMessageLength - 1) + "\U0001F600" + "tail";

        var thrown = await FailureAsync("x", message, null);

        thrown.Message.Should().Be(new string('m', PoolCallLimits.MaxErrorMessageLength - 1));
    }

    [Fact]
    public async Task An_error_code_from_a_peer_is_cut()
    {
        var thrown = await FailureAsync(new string('c', PoolCallLimits.MaxErrorCodeLength + 100), "m", null);

        thrown.Code.Should().HaveLength(PoolCallLimits.MaxErrorCodeLength);
    }

    [Fact]
    public async Task A_received_code_with_a_line_break_arrives_escaped()
    {
        var thrown = await FailureAsync("bad\r\ncode\nnext", "m", null);

        thrown.Code.Should().Be("bad\\r\\ncode\\nnext");
    }

    [Fact]
    public async Task A_peer_that_sends_a_null_error_code_ends_the_session()
    {
        await using var peer = new RawPeer();

        var call = () => peer.AnswerAsync(null, "m", null);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await peer.End.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
    }

    private static async Task<PoolCallException> FailureAsync(string code, string message, Dictionary<string, string?>? data)
    {
        await using var peer = new RawPeer();
        var call = () => peer.AnswerAsync(code, message, data);
        return (await call.Should().ThrowAsync<PoolCallException>()).Which;
    }

    private sealed class RawPeer : IAsyncDisposable
    {
        private readonly DuplexStreams streams = new();
        private readonly PoolSession session;
        private readonly CancellationTokenSource shutdown = new();

        public RawPeer()
        {
            session = new PoolSession(streams.AInput, streams.AOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
            End = session.RunAsync(shutdown.Token);
        }

        public Task<PoolSessionEnd> End { get; }

        public async Task AnswerAsync(string? code, string message, Dictionary<string, string?>? data)
        {
            var call = session.CallAsync("x", JsonDocument.Parse("null").RootElement);
            var frame = await PoolFrameCodec.ReadAsync(streams.BInput, CancellationToken.None).AsTask().WaitAsync(HangGuard);
            var id = PoolProtocolJson.FromFrame(frame!.Value, PoolProtocolJson.Default.PoolRequest).Id;
            var body = JsonSerializer.SerializeToUtf8Bytes(new { id, ok = false, error = new { code, message, data } });
            await PoolFrameCodec.WriteAsync(streams.BOutput, new PoolFrame(PoolFrameKind.Response, body), CancellationToken.None);
            await call.WaitAsync(HangGuard);
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync();
            await End.WaitAsync(HangGuard);
            await session.DisposeAsync();
            await streams.DisposeAsync();
            shutdown.Dispose();
        }
    }
}
