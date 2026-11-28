using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Infrastructure.Plugins;

internal static class TelemetrySampleIdentity
{
    private static readonly Guid IdNamespace = new("94fa4f67-b671-44f1-b8d4-c66098aa2e00");

    public static TelemetryRecordedTime RecordedAt(
        DateTimeOffset? sourceObservedAtUtc,
        DateTimeOffset capturedAtUtc,
        DateTimeOffset? lastRecordedAtUtc,
        TimeSpan window)
    {
        var fromSource = sourceObservedAtUtc is { } source
            && source >= capturedAtUtc - window
            && source <= capturedAtUtc + window
            && (lastRecordedAtUtc is not { } last || source >= last - window);
        var chosen = fromSource ? sourceObservedAtUtc!.Value : capturedAtUtc;

        var ticks = chosen.UtcTicks;
        return new TelemetryRecordedTime(new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero), fromSource);
    }

    public static DateTimeOffset? StateOrderingInstant(DateTimeOffset? sourceObservedAtUtc, DateTimeOffset capturedAtUtc, TimeSpan window) =>
        sourceObservedAtUtc is { } source && source < capturedAtUtc - window
            ? capturedAtUtc
            : NotAheadOfCapture(sourceObservedAtUtc, capturedAtUtc, window);

    public static DateTimeOffset? NotAheadOfCapture(DateTimeOffset? sourceObservedAtUtc, DateTimeOffset capturedAtUtc, TimeSpan window) =>
        sourceObservedAtUtc is { } source && source > capturedAtUtc + window ? capturedAtUtc + window : sourceObservedAtUtc;

    public static Guid ForNumber(Guid deviceSourceId, string metricName, DateTimeOffset recordedAtUtc, double value) =>
        Compute(deviceSourceId, metricName, recordedAtUtc, (byte)'n', value.ToString("R", CultureInfo.InvariantCulture));

    public static Guid ForText(Guid deviceSourceId, string metricName, DateTimeOffset recordedAtUtc, string value) =>
        Compute(deviceSourceId, metricName, recordedAtUtc, (byte)'t', value);

    public static Guid ForBool(Guid deviceSourceId, string metricName, DateTimeOffset recordedAtUtc, bool value) =>
        Compute(deviceSourceId, metricName, recordedAtUtc, (byte)'b', value ? "true" : "false");

    private static Guid Compute(Guid deviceSourceId, string metricName, DateTimeOffset recordedAtUtc, byte kind, string valueText)
    {
        var nameLength = Encoding.UTF8.GetByteCount(metricName);
        var valueLength = Encoding.UTF8.GetByteCount(valueText);
        var length = 16 + 16 + 8 + 1 + 4 + nameLength + 4 + valueLength;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var name = rented.AsSpan(0, length);
            IdNamespace.TryWriteBytes(name[..16], bigEndian: true, out _);
            deviceSourceId.TryWriteBytes(name.Slice(16, 16), bigEndian: true, out _);
            BinaryPrimitives.WriteInt64BigEndian(name.Slice(32, 8), recordedAtUtc.UtcTicks);
            name[40] = kind;
            BinaryPrimitives.WriteInt32BigEndian(name.Slice(41, 4), nameLength);
            Encoding.UTF8.GetBytes(metricName, name.Slice(45, nameLength));
            BinaryPrimitives.WriteInt32BigEndian(name.Slice(45 + nameLength, 4), valueLength);
            Encoding.UTF8.GetBytes(valueText, name.Slice(49 + nameLength, valueLength));

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(name, hash);
            hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return new Guid(hash[..16], bigEndian: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

internal readonly record struct TelemetryRecordedTime(DateTimeOffset At, bool FromSource);
