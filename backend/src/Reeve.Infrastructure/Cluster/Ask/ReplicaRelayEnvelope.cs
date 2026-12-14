using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Cluster.Ask;

public sealed record ReplicaRelayRequest(
    [property: JsonPropertyName("id"), JsonRequired] Guid Id,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("expectedProcess")] Guid? ExpectedProcess,
    [property: JsonPropertyName("body"), JsonRequired] string Body,
    [property: JsonPropertyName("issuedAt"), JsonConverter(typeof(FixedWidthInstantConverter))] DateTimeOffset? IssuedAtUtc = null);

public sealed class FixedWidthInstantConverter : JsonConverter<DateTimeOffset>
{
    private const string Layout = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDateTimeOffset();

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString(Layout, CultureInfo.InvariantCulture));
}

[JsonConverter(typeof(JsonStringEnumConverter<ReplicaRelayStatus>))]
public enum ReplicaRelayStatus
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("gone")] Gone,
    [JsonStringEnumMemberName("busy")] Busy,
    [JsonStringEnumMemberName("failed")] Failed,
}

public sealed record ReplicaRelayAnswer(
    [property: JsonPropertyName("id"), JsonRequired] Guid Id,
    [property: JsonPropertyName("status"), JsonRequired] ReplicaRelayStatus Status,
    [property: JsonPropertyName("body")] string? Body);

/// <summary>
/// Seals what replicas ask each other over the Redis relay. Redis is not trusted with these: whoever can write to it can
/// publish to the relay, so a request opens only if it was sealed under the cluster's Data Protection key ring, and it
/// opens once. A sealed request carries the time it was issued; one older than <see cref="MaxRequestAge"/> (or dated too
/// far ahead) is refused, and one whose id this replica already opened is refused as a replay, so a captured request
/// (a door command, a fabric removal, a restart) cannot be published again. A request from a replica that predates the
/// issued-at stamp (a mixed-version roll) opens without it, still only once.
/// </summary>
public sealed class ReplicaRelayEnvelope
{
    internal const string ProtectorPurpose = "Reeve.ReplicaRequestRelay";

    internal static readonly TimeSpan MaxRequestAge = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan MaxClockAhead = TimeSpan.FromMinutes(2);

    private readonly TimeProvider time;

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> openedRequests = new();

    private long nextPruneTicks;

    public ReplicaRelayEnvelope(IDataProtectionProvider dataProtectionProvider)
        : this(dataProtectionProvider, TimeProvider.System)
    {
    }

    internal ReplicaRelayEnvelope(IDataProtectionProvider dataProtectionProvider, TimeProvider time)
    {
        this.time = time;
        requests = dataProtectionProvider.CreateProtector(ProtectorPurpose, "request");
        answers = dataProtectionProvider.CreateProtector(ProtectorPurpose, "answer");
        requestGeometry = new Lazy<SealGeometry>(() => Calibrate(requests));
        answerGeometry = new Lazy<SealGeometry>(() => Calibrate(answers));
    }

    private const byte Format = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IDataProtector requests;
    private readonly Lazy<SealGeometry> requestGeometry;
    private readonly Lazy<SealGeometry> answerGeometry;
    private readonly IDataProtector answers;

    public ReadOnlyMemory<byte> SealRequest(ReplicaRelayRequest request) =>
        Seal(requests, request.IssuedAtUtc is null ? request with { IssuedAtUtc = time.GetUtcNow() } : request);

    public ReadOnlyMemory<byte> SealAnswer(ReplicaRelayAnswer answer) => Seal(answers, answer);

    public int SealedRequestSize(string kind, string body, bool processAddressed) =>
        SealedSize(requestGeometry.Value, new ReplicaRelayRequest(Guid.Empty, kind, processAddressed ? Guid.Empty : null, body, DateTimeOffset.UnixEpoch));

    public int SealedAnswerSize(string body) =>
        SealedSize(answerGeometry.Value, new ReplicaRelayAnswer(Guid.Empty, ReplicaRelayStatus.Ok, body));

    public ReplicaRelayRequest? OpenRequest(ReadOnlyMemory<byte> bytes)
    {
        if (Open<ReplicaRelayRequest>(requests, bytes) is not { } request)
            return null;

        var now = time.GetUtcNow();
        if (request.IssuedAtUtc is { } issued && (issued < now - MaxRequestAge || issued > now + MaxClockAhead))
            return null;

        PruneOpened(now);
        return openedRequests.TryAdd(request.Id, now + MaxRequestAge + MaxClockAhead) ? request : null;
    }

    private void PruneOpened(DateTimeOffset now)
    {
        var due = Interlocked.Read(ref nextPruneTicks);
        if (now.UtcTicks < due || Interlocked.CompareExchange(ref nextPruneTicks, (now + TimeSpan.FromMinutes(1)).UtcTicks, due) != due)
            return;
        foreach (var (id, forgetAt) in openedRequests)
            if (forgetAt <= now)
                openedRequests.TryRemove(id, out _);
    }

    public ReplicaRelayAnswer? OpenAnswer(ReadOnlyMemory<byte> bytes, Guid requestId) =>
        Open<ReplicaRelayAnswer>(answers, bytes) is { } answer && answer.Id == requestId ? answer : null;

    private static int SealedSize<T>(SealGeometry geometry, T value) =>
        geometry.SealedLength(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions).Length);

    private const int MaxBlockProbe = 256;

    private static SealGeometry Calibrate(IDataProtector protector)
    {
        var empty = protector.Protect([]).Length;
        for (var block = 1; block <= MaxBlockProbe; block++)
        {
            if (protector.Protect(new byte[block]).Length != empty)
                return new SealGeometry(1 + empty, block);
        }

        throw new InvalidOperationException("The data protection algorithm does not seal in blocks of at most 256 bytes, so the relay cannot compute the size of what it seals.");
    }

    private readonly record struct SealGeometry(int EmptyLength, int Block)
    {
        public int SealedLength(int plaintextLength) => EmptyLength + (Block * (plaintextLength / Block));
    }

    private static ReadOnlyMemory<byte> Seal<T>(IDataProtector protector, T value)
    {
        var sealedJson = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));
        var bytes = new byte[sealedJson.Length + 1];
        bytes[0] = Format;
        sealedJson.CopyTo(bytes, 1);
        return bytes;
    }

    private static T? Open<T>(IDataProtector protector, ReadOnlyMemory<byte> bytes)
        where T : class
    {
        if (bytes.Length < 2 || bytes.Span[0] != Format)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(protector.Unprotect(bytes.Span[1..].ToArray()), JsonOptions);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }
}
