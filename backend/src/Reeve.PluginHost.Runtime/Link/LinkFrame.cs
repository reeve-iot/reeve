using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal enum LinkFrameKind
{
    Call,
    Cancel,
    Ok,
    Failed,
    Post,
}

internal sealed record LinkHeader(
    LinkFrameKind Kind,
    long Id = 0,
    string? Target = null,
    IReadOnlyDictionary<string, string>? Meta = null,
    LinkOptions? Options = null,
    string? Code = null,
    string? Message = null,
    IReadOnlyDictionary<string, string>? Data = null);

internal sealed record LinkOptions(
    TimeSpan? Deadline,
    string? Lane,
    string? Owner,
    PoolCallClass Class,
    string? Work,
    Guid? Instance,
    bool MayRepeat,
    Guid? Binding,
    string? HomeHint,
    string? Replica)
{
    public static LinkOptions Of(PoolCallOptions options)
    {
        var plain = new LinkOptions(options.Deadline, options.Lane, options.Owner, options.Class, options.Work, null, false, null, null, null);
        return options.Route switch
        {
            null => plain,
            PoolRoute.Instance instance => plain with { Instance = instance.InstanceId, MayRepeat = instance.MayRepeat },
            PoolRoute.Binding binding => plain with { Binding = binding.BindingId, HomeHint = binding.HomeHint },
            PoolRoute.Replica replica => plain with { Replica = replica.ReplicaId },
            _ => throw new InvalidOperationException($"The route {options.Route.GetType().Name} is not a known case."),
        };
    }

    public PoolCallOptions ToCallOptions() => new(Deadline, Lane, Owner, Class, RouteOf(), Work);

    private PoolRoute? RouteOf() => this switch
    {
        { Instance: { } instance } => new PoolRoute.Instance(instance, MayRepeat),
        { Binding: { } binding } => new PoolRoute.Binding(binding, HomeHint),
        { Replica: { } replica } => new PoolRoute.Replica(replica),
        _ => null,
    };
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(LinkHeader))]
internal sealed partial class LinkFrameJson : JsonSerializerContext;

internal sealed record LinkFrame(LinkHeader Header, ReadOnlyMemory<byte> Payload)
{
    public const int MaxBytes = 64 << 20;

    private const int LengthBytes = 8;

    public byte[] ToBytes()
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(Header, LinkFrameJson.Default.LinkHeader);
        var frame = new byte[LengthBytes + header.Length + Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, header.Length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), Payload.Length);
        header.CopyTo(frame, LengthBytes);
        Payload.CopyTo(frame.AsMemory(LengthBytes + header.Length));
        return frame;
    }

    public static async Task<LinkFrame> ReadAsync(Stream stream, LinkLimits limits, CancellationToken cancellationToken)
    {
        var lengths = new byte[LengthBytes];
        await stream.ReadExactlyAsync(lengths, cancellationToken).ConfigureAwait(false);
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(lengths);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(lengths.AsSpan(4));
        if (headerLength <= 0 || headerLength > limits.HeaderBytes || payloadLength < 0 || payloadLength > limits.PayloadBytes)
        {
            throw new InvalidDataException($"A frame of the link has a header of {headerLength} and a payload of {payloadLength} bytes; {limits.HeaderBytes} and {limits.PayloadBytes} are allowed.");
        }

        var body = new byte[headerLength + payloadLength];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        var header = JsonSerializer.Deserialize(body.AsSpan(0, headerLength), LinkFrameJson.Default.LinkHeader)
            ?? throw new InvalidDataException("A frame of the link has no header.");
        return new LinkFrame(header, body.AsMemory(headerLength));
    }
}
