using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PoolBase64UrlBytesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(3071)]
    [InlineData(3072)]
    [InlineData(3073)]
    [InlineData(262144)]
    public void Bytes_of_any_length_are_written_as_one_base64url_text_and_read_back(int length)
    {
        var data = Bytes(length);

        var json = JsonSerializer.Serialize(new PluginFileChunk(data, true), PoolPluginJson.Default.PluginFileChunk);

        json.Should().Be($$"""{"data":"{{Base64Url.EncodeToString(data)}}","end":true}""");
        JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginFileChunk)!.Data.Should().Equal(data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_text_split_over_several_segments_is_read(bool escaped)
    {
        var data = Bytes(4000);
        var text = Base64Url.EncodeToString(data);
        if (escaped)
        {
            text = $"\\u{(int)text[0]:x4}{text[1..]}";
        }

        Read($$"""{"data":"{{text}}","end":true}""", 7).Data.Should().Equal(data);
    }

    [Fact]
    public void An_escaped_text_in_one_piece_is_read()
    {
        var json = """{"data":"\u0041QID","end":true}""";

        JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginFileChunk)!.Data.Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData("\"not*base64url\"")]
    [InlineData("\"A\"")]
    [InlineData("\"\\u002aAAA\"")]
    [InlineData("12")]
    public void A_value_that_is_no_base64url_text_is_refused(string value)
    {
        var json = $$"""{"data":{{value}},"end":true}""";

        FluentActions.Invoking(() => JsonSerializer.Deserialize(json, PoolPluginJson.Default.PluginFileChunk))
            .Should().Throw<JsonException>();
        FluentActions.Invoking(() => Read(json, 3)).Should().Throw<JsonException>();
    }

    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(index => (byte)(index * 31 + 251)).ToArray();

    private static PluginFileChunk Read(string json, int segmentLength)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var first = new Segment(bytes.AsMemory(0, Math.Min(segmentLength, bytes.Length)), 0);
        var last = first;
        for (var start = segmentLength; start < bytes.Length; start += segmentLength)
        {
            last = last.Append(bytes.AsMemory(start, Math.Min(segmentLength, bytes.Length - start)));
        }

        var reader = new Utf8JsonReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        return JsonSerializer.Deserialize(ref reader, PoolPluginJson.Default.PluginFileChunk)!;
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
