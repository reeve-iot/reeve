using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

internal sealed class PoolBase64UrlBytesConverter : JsonConverter<byte[]>
{
    private const int PieceBytes = 3072;
    private const int PieceText = PieceBytes / 3 * 4;

    public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Bytes are carried as base64url text.");
        }

        try
        {
            return !reader.HasValueSequence && !reader.ValueIsEscaped
                ? Base64Url.DecodeFromUtf8(reader.ValueSpan)
                : DecodeCopy(ref reader);
        }
        catch (FormatException exception)
        {
            throw new JsonException("The bytes are not valid base64url text.", exception);
        }
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
    {
        Span<byte> text = stackalloc byte[PieceText];
        ReadOnlySpan<byte> rest = value;
        do
        {
            var piece = rest[..Math.Min(rest.Length, PieceBytes)];
            rest = rest[piece.Length..];
            var written = Base64Url.EncodeToUtf8(piece, text);
            writer.WriteStringValueSegment(text[..written], rest.IsEmpty);
        }
        while (!rest.IsEmpty);
    }

    private static byte[] DecodeCopy(ref Utf8JsonReader reader)
    {
        var length = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var copied = reader.CopyString(buffer);
            return Base64Url.DecodeFromUtf8(buffer.AsSpan(0, copied));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
