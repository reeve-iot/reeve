using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolMessagesTests
{
    [Fact]
    public void A_request_survives_the_frame_round_trip()
    {
        using var document = JsonDocument.Parse("{\"a\":1}");
        var request = new PoolRequest(7, "pool.ping", document.RootElement.Clone(), 5000, new Dictionary<string, string> { ["depth"] = "2" });

        var frame = PoolProtocolJson.ToFrame(PoolFrameKind.Request, request, PoolProtocolJson.Default.PoolRequest);
        var read = PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        frame.Kind.Should().Be(PoolFrameKind.Request);
        read.Id.Should().Be(7);
        read.Target.Should().Be("pool.ping");
        read.DeadlineMs.Should().Be(5000);
        read.Meta!["depth"].Should().Be("2");
        read.Payload.GetProperty("a").GetInt32().Should().Be(1);
    }

    [Fact]
    public void A_response_without_payload_or_error_writes_neither_property()
    {
        var frame = PoolProtocolJson.ToFrame(PoolFrameKind.Response, new PoolResponse(7, true, null, null), PoolProtocolJson.Default.PoolResponse);

        Encoding.UTF8.GetString(frame.Payload.Span).Should().Be("{\"id\":7,\"ok\":true}");
    }

    [Fact]
    public void A_payload_that_is_not_the_message_is_refused()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, "[1,2]"u8.ToArray());

        var act = () => PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        act.Should().Throw<PoolProtocolException>().Which.Code.Should().Be("frame_payload_invalid");
    }

    [Fact]
    public void A_null_payload_is_refused()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, "null"u8.ToArray());

        var act = () => PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        act.Should().Throw<PoolProtocolException>().Which.Code.Should().Be("frame_payload_invalid");
    }

    [Fact]
    public void A_request_without_a_required_member_is_refused()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, "{\"id\":7}"u8.ToArray());

        var act = () => PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        act.Should().Throw<PoolProtocolException>().Which.Code.Should().Be("frame_payload_invalid");
    }

    [Fact]
    public void A_request_without_a_payload_is_refused()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, "{\"id\":7,\"target\":\"pool.ping\"}"u8.ToArray());

        var act = () => PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        act.Should().Throw<PoolProtocolException>().Which.Code.Should().Be("frame_payload_invalid");
    }

    [Fact]
    public void A_hello_with_a_null_build_is_refused()
    {
        var json = $"{{\"build\":null,\"poolId\":\"default\",\"poolReplicaId\":\"{Guid.NewGuid()}\",\"processId\":1}}";
        var frame = new PoolFrame(PoolFrameKind.Hello, Encoding.UTF8.GetBytes(json));

        var act = () => PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolHello);

        act.Should().Throw<PoolProtocolException>().Which.Code.Should().Be("frame_payload_invalid");
    }

    [Fact]
    public void A_response_without_payload_or_error_reads_back()
    {
        var frame = new PoolFrame(PoolFrameKind.Response, "{\"id\":7,\"ok\":true}"u8.ToArray());

        var read = PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolResponse);

        read.Id.Should().Be(7);
        read.Ok.Should().BeTrue();
        read.Payload.Should().BeNull();
        read.Error.Should().BeNull();
    }

    [Fact]
    public void A_request_without_deadline_or_meta_reads_back()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, "{\"id\":7,\"target\":\"pool.ping\",\"payload\":{}}"u8.ToArray());

        var read = PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);

        read.DeadlineMs.Should().BeNull();
        read.Meta.Should().BeNull();
    }

    [Fact]
    public void The_build_is_never_blank()
    {
        PoolBuild.Current.Should().NotBeNullOrWhiteSpace();
    }
}
