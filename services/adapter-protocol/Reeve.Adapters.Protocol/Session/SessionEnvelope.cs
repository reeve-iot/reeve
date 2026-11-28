using System.Text.Json;

namespace Reeve.Adapters.Protocol.Session;

/// <summary>The WS session frame envelope: <c>{messageId, type, payload}</c>. <c>DataKind</c> is an OPEN
/// string sub-discriminator for DATA frames — null, and off the wire, for every other frame.</summary>
public record SessionEnvelope(
    string MessageId,
    SessionFrameType Type,
    JsonElement? Payload = null,
    string? DataKind = null
);

/// <summary>Defined, non-throwing failure reasons for parsing/reading a session frame.</summary>
public enum SessionParseError
{
    /// <summary>No error — the operation succeeded.</summary>
    None = 0,

    /// <summary>The input was not well-formed JSON.</summary>
    MalformedJson,

    /// <summary>The envelope had no (or an empty) <c>messageId</c>.</summary>
    MissingMessageId,

    /// <summary>The <c>type</c> discriminator was absent or not a recognized <see cref="SessionFrameType"/>.</summary>
    UnknownFrameType,

    /// <summary>The requested payload type could not be read from the frame's payload.</summary>
    PayloadTypeMismatch
}

/// <summary>Result of parsing a raw wire string into a <see cref="SessionEnvelope"/>. Never throws.</summary>
public readonly record struct SessionParseResult(
    bool IsSuccess,
    SessionEnvelope? Envelope,
    SessionParseError Error)
{
    public static SessionParseResult Success(SessionEnvelope envelope) => new(true, envelope, SessionParseError.None);
    public static SessionParseResult Fail(SessionParseError error) => new(false, null, error);
}

/// <summary>Result of reading a typed payload out of a <see cref="SessionEnvelope"/>. Never throws.</summary>
/// <typeparam name="T">The expected payload model.</typeparam>
public readonly record struct PayloadReadResult<T>(
    bool IsSuccess,
    T? Payload,
    SessionParseError Error)
{
    public static PayloadReadResult<T> Success(T payload) => new(true, payload, SessionParseError.None);
    public static PayloadReadResult<T> Fail(SessionParseError error) => new(false, default, error);
}
