using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.Adapters.Protocol.Session;

/// <summary>Typed (de)serialization for the WS workload-gateway session protocol. Frames are at-least-once and
/// re-sends reuse the original messageId, so consumers must de-dupe on it; parsing never throws.</summary>
public static class SessionProtocol
{
    internal const string ReflectionSeamMessage =
        "Binds T by reflection unless it is one of this package's wire records. Pass a JsonTypeInfo<T> from a " +
        "source-generated context (camelCase, omit nulls) to keep the call trim- and NativeAOT-safe.";

    private static readonly IReadOnlyDictionary<SessionFrameType, Type> ExpectedPayloadType =
        new Dictionary<SessionFrameType, Type>
        {
            [SessionFrameType.Hello] = typeof(HelloFrame),
            [SessionFrameType.HelloAck] = typeof(HelloAckFrame),
            [SessionFrameType.Ack] = typeof(AckFrame),
            [SessionFrameType.Snapshot] = typeof(SnapshotPayload),
            [SessionFrameType.Command] = typeof(AdapterCommand),
            [SessionFrameType.CommandResponse] = typeof(AdapterCommandResponse),
            [SessionFrameType.Reauth] = typeof(ReauthFrame),
            [SessionFrameType.Close] = typeof(CloseFrame),
            [SessionFrameType.Error] = typeof(ErrorFrame)
        };

    private static readonly HashSet<Type> DataPayloadTypes =
    [
        typeof(DeviceStateMessage),
        typeof(DiscoveredDeviceMessage),
        typeof(AdapterHealthMessage)
    ];

    private static string NewMessageId() => Guid.NewGuid().ToString();

    private static SessionEnvelope Envelope<T>(SessionFrameType type, T payload) =>
        new(NewMessageId(), type, JsonSerializer.SerializeToElement(payload, AdapterProtocolJson.Info<T>()));

    private static SessionEnvelope DataEnvelope<T>(T payload, string dataKind, JsonTypeInfo<T> typeInfo) =>
        new(NewMessageId(), SessionFrameType.Data, JsonSerializer.SerializeToElement(payload, typeInfo), dataKind);

    public static SessionEnvelope CreateHello(HelloFrame hello) => Envelope(SessionFrameType.Hello, hello);

    public static SessionEnvelope CreateHelloAck(HelloAckFrame ack) => Envelope(SessionFrameType.HelloAck, ack);

    public static SessionEnvelope CreateReauth(ReauthFrame reauth) => Envelope(SessionFrameType.Reauth, reauth);

    public static SessionEnvelope CreateClose(CloseFrame close) => Envelope(SessionFrameType.Close, close);

    public static SessionEnvelope CreateError(ErrorFrame error) => Envelope(SessionFrameType.Error, error);

    public static SessionEnvelope CreateSnapshot(SnapshotPayload snapshot) => Envelope(SessionFrameType.Snapshot, snapshot);

    /// <summary>The largest frame the workload gateway accepts, in bytes of UTF-8 JSON. A larger frame closes the session.</summary>
    public const int MaxFrameBytes = 1024 * 1024;

    /// <summary>Splits <paramref name="snapshot"/> into as few <see cref="SessionFrameType.Snapshot"/> frames as fit
    /// under <paramref name="maxFrameBytes"/> each, keeping entry order. The gateway upserts every entry, so several
    /// frames apply as one snapshot. Always returns at least one frame.</summary>
    /// <exception cref="SnapshotEntryTooLargeException">One entry does not fit a frame on its own; nothing is returned.</exception>
    public static IReadOnlyList<SessionEnvelope> CreateSnapshotFrames(SnapshotPayload snapshot, int maxFrameBytes = MaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var emptyBytes = SnapshotFrameBytes([], []);
        var frames = new List<SessionEnvelope>();
        var devices = new List<DiscoveredDeviceMessage>();
        var states = new List<DeviceStateMessage>();
        var size = emptyBytes;

        void Place(string section, int index, int entryBytes, int count)
        {
            if (emptyBytes + entryBytes > maxFrameBytes)
            {
                throw new SnapshotEntryTooLargeException(section, index, emptyBytes + entryBytes, maxFrameBytes);
            }

            var cost = entryBytes + (count > 0 ? 1 : 0);
            if (size + cost <= maxFrameBytes)
            {
                size += cost;
                return;
            }

            frames.Add(CreateSnapshot(new SnapshotPayload(devices, states)));
            devices = [];
            states = [];
            size = emptyBytes + entryBytes;
        }

        var sourceDevices = snapshot.Devices ?? [];
        for (var i = 0; i < sourceDevices.Count; i++)
        {
            Place("devices", i, SnapshotFrameBytes([sourceDevices[i]], []) - emptyBytes, devices.Count);
            devices.Add(sourceDevices[i]);
        }

        var sourceStates = snapshot.States ?? [];
        for (var i = 0; i < sourceStates.Count; i++)
        {
            Place("states", i, SnapshotFrameBytes([], [sourceStates[i]]) - emptyBytes, states.Count);
            states.Add(sourceStates[i]);
        }

        frames.Add(CreateSnapshot(new SnapshotPayload(devices, states)));
        return frames;
    }

    private static int SnapshotFrameBytes(IReadOnlyList<DiscoveredDeviceMessage> devices, IReadOnlyList<DeviceStateMessage> states) =>
        SerializeToUtf8Bytes(CreateSnapshot(new SnapshotPayload(devices, states))).Length;

    public static SessionEnvelope CreateCommand(AdapterCommand command) => Envelope(SessionFrameType.Command, command);

    public static SessionEnvelope CreateCommandResponse(AdapterCommandResponse response) =>
        Envelope(SessionFrameType.CommandResponse, response);

    /// <summary>Creates an <see cref="SessionFrameType.Ack"/> envelope for the given <paramref name="ackedMessageId"/>.</summary>
    public static SessionEnvelope CreateAck(string ackedMessageId) =>
        Envelope(SessionFrameType.Ack, new AckFrame(ackedMessageId));

    /// <summary>Creates a payload-less <see cref="SessionFrameType.Heartbeat"/> envelope.</summary>
    public static SessionEnvelope CreateHeartbeat() => new(NewMessageId(), SessionFrameType.Heartbeat);

    /// <summary>The generic extensibility seam: a Data envelope tagged with an ARBITRARY dataKind, so a
    /// downstream package can introduce its own kind without editing this core.</summary>
    [RequiresUnreferencedCode(ReflectionSeamMessage)]
    [RequiresDynamicCode(ReflectionSeamMessage)]
    public static SessionEnvelope CreateData<T>(T payload, string dataKind) =>
        DataEnvelope(payload, dataKind, AdapterProtocolJson.Info<T>());

    /// <summary>The trim- and NativeAOT-safe form of <see cref="CreateData{T}(T, string)"/>: the payload is written with
    /// <paramref name="typeInfo"/>, so its context must use the wire's camelCase + omit-null options.</summary>
    public static SessionEnvelope CreateData<T>(T payload, string dataKind, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return DataEnvelope(payload, dataKind, typeInfo);
    }

    /// <summary>A Data envelope tagged with the matching well-known <see cref="SessionDataKinds"/> value, so the
    /// receiver routes deterministically rather than by a shape heuristic.</summary>
    public static SessionEnvelope CreateData(DeviceStateMessage state) => DataEnvelope(state, SessionDataKinds.State, AdapterProtocolJson.Info<DeviceStateMessage>());

    /// <inheritdoc cref="CreateData(DeviceStateMessage)"/>
    public static SessionEnvelope CreateData(DiscoveredDeviceMessage discovered) => DataEnvelope(discovered, SessionDataKinds.Discovered, AdapterProtocolJson.Info<DiscoveredDeviceMessage>());

    /// <inheritdoc cref="CreateData(DeviceStateMessage)"/>
    public static SessionEnvelope CreateData(AdapterHealthMessage health) => DataEnvelope(health, SessionDataKinds.Health, AdapterProtocolJson.Info<AdapterHealthMessage>());

    /// <summary>Serializes an envelope to its canonical camelCase wire JSON string.</summary>
    public static string Serialize(SessionEnvelope envelope) => JsonSerializer.Serialize(envelope, AdapterProtocolJsonContext.Default.SessionEnvelope);

    /// <summary>Serializes an envelope to UTF-8 bytes (convenient for WS binary/text send).</summary>
    public static byte[] SerializeToUtf8Bytes(SessionEnvelope envelope) =>
        JsonSerializer.SerializeToUtf8Bytes(envelope, AdapterProtocolJsonContext.Default.SessionEnvelope);

    /// <summary>Parses a raw wire string into a <see cref="SessionEnvelope"/>. Returns a defined
    /// <see cref="SessionParseError"/> — never throws — so a socket read-loop survives bad input.</summary>
    public static SessionParseResult Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return SessionParseResult.Fail(SessionParseError.MalformedJson);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return SessionParseResult.Fail(SessionParseError.MalformedJson);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return SessionParseResult.Fail(SessionParseError.MalformedJson);

            if (!TryGetProperty(root, "messageId", out var messageIdElement) ||
                messageIdElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(messageIdElement.GetString()))
            {
                return SessionParseResult.Fail(SessionParseError.MissingMessageId);
            }

            if (!TryGetProperty(root, "type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !TryParseFrameType(typeElement.GetString(), out var frameType))
            {
                return SessionParseResult.Fail(SessionParseError.UnknownFrameType);
            }

            JsonElement? payload = null;
            if (TryGetProperty(root, "payload", out var payloadElement) &&
                payloadElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                payload = payloadElement.Clone();
            }

            string? dataKind = null;
            if (frameType == SessionFrameType.Data &&
                TryGetProperty(root, "dataKind", out var dataKindElement) &&
                dataKindElement.ValueKind == JsonValueKind.String &&
                TryReadDataKindName(dataKindElement.GetString(), out var parsedKind))
            {
                dataKind = parsedKind;
            }

            var envelope = new SessionEnvelope(messageIdElement.GetString()!, frameType, payload, dataKind);
            return SessionParseResult.Success(envelope);
        }
    }

    /// <summary>Parses UTF-8 wire bytes into a <see cref="SessionEnvelope"/> (never throws).</summary>
    public static SessionParseResult Parse(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            return Parse(System.Text.Encoding.UTF8.GetString(utf8Json));
        }
        catch (Exception)
        {
            return SessionParseResult.Fail(SessionParseError.MalformedJson);
        }
    }

    /// <summary>Deserializes the frame's payload to <typeparamref name="T"/>, dispatching on frame type. Returns
    /// PayloadTypeMismatch — never throws — on a wrong type, an absent payload, or a bind failure.</summary>
    public static PayloadReadResult<T> TryReadPayload<T>(SessionEnvelope envelope)
    {
        if (envelope.Payload is not { } payload || payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);

        if (!IsPayloadTypeValidForFrame(envelope.Type, typeof(T)))
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);

        return Bind(payload, AdapterProtocolJson.Info<T>());
    }

    /// <summary>The generic extensibility read seam: binds a Data frame's payload ONLY when its dataKind matches,
    /// so a downstream consumer can read its own record off its own kind. Never throws.</summary>
    [RequiresUnreferencedCode(ReflectionSeamMessage)]
    [RequiresDynamicCode(ReflectionSeamMessage)]
    public static PayloadReadResult<T> TryReadData<T>(SessionEnvelope envelope, string expectedDataKind) =>
        ReadData(envelope, expectedDataKind, AdapterProtocolJson.Info<T>());

    /// <summary>The trim- and NativeAOT-safe form of <see cref="TryReadData{T}(SessionEnvelope, string)"/>: the payload
    /// is bound with <paramref name="typeInfo"/>, whose context must use the wire's camelCase + omit-null options.</summary>
    public static PayloadReadResult<T> TryReadData<T>(SessionEnvelope envelope, string expectedDataKind, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return ReadData(envelope, expectedDataKind, typeInfo);
    }

    private static PayloadReadResult<T> ReadData<T>(SessionEnvelope envelope, string expectedDataKind, JsonTypeInfo<T> typeInfo)
    {
        if (envelope.Type != SessionFrameType.Data ||
            !string.Equals(envelope.DataKind, expectedDataKind, StringComparison.Ordinal))
        {
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);
        }

        if (envelope.Payload is not { } payload || payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);

        return Bind(payload, typeInfo);
    }

    private static PayloadReadResult<T> Bind<T>(JsonElement payload, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            var value = payload.Deserialize(typeInfo);
            return value is null
                ? PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch)
                : PayloadReadResult<T>.Success(value);
        }
        catch (JsonException)
        {
            return PayloadReadResult<T>.Fail(SessionParseError.PayloadTypeMismatch);
        }
    }

    private static bool IsPayloadTypeValidForFrame(SessionFrameType frameType, Type requested)
    {
        if (frameType == SessionFrameType.Data)
            return DataPayloadTypes.Contains(requested);

        return ExpectedPayloadType.TryGetValue(frameType, out var expected) && expected == requested;
    }

    private static bool TryParseFrameType(string? raw, out SessionFrameType frameType)
    {
        frameType = default;
        if (string.IsNullOrEmpty(raw))
            return false;

        var first = raw[0];
        if (first == '-' || first == '+' || (first >= '0' && first <= '9'))
            return false;

        return Enum.TryParse(raw, ignoreCase: true, out frameType) && Enum.IsDefined(frameType);
    }

    private static bool TryReadDataKindName(string? raw, out string dataKind)
    {
        dataKind = string.Empty;
        if (string.IsNullOrEmpty(raw))
            return false;

        var first = raw[0];
        if (first == '-' || first == '+' || (first >= '0' && first <= '9'))
            return false;

        dataKind = raw;
        return true;
    }

    private static bool TryGetProperty(JsonElement obj, string camelCaseName, out JsonElement value) =>
        obj.TryGetProperty(camelCaseName, out value);
}
