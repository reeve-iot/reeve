using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Metrics;

internal enum MeterTagKind : byte
{
    Null,
    Text,
    Boolean,
    Whole,
    Unsigned,
    Number,
    NonFinite,
    Object,
}

internal readonly struct MeterTagValue : IEquatable<MeterTagValue>
{
    private const int NonFiniteTextLength = 9;
    private const int SingleBufferLength = 32;

    private MeterTagValue(MeterTagKind kind, long bits, string? text, object? reference = null)
    {
        Kind = kind;
        Bits = bits;
        Text = text;
        Reference = reference;
    }

    public MeterTagKind Kind { get; }

    public long Bits { get; }

    public string? Text { get; }

    public object? Reference { get; }

    public int TextLength => Kind == MeterTagKind.NonFinite ? NonFiniteTextLength : Text?.Length ?? 0;

    public bool NeedsResolving => Kind == MeterTagKind.Object && Text is null;

    public static bool operator ==(MeterTagValue left, MeterTagValue right) => left.Equals(right);

    public static bool operator !=(MeterTagValue left, MeterTagValue right) => !left.Equals(right);

    public static MeterTagValue From(object? value) => value switch
    {
        null => default,
        string text => new MeterTagValue(MeterTagKind.Text, 0, text),
        bool flag => new MeterTagValue(MeterTagKind.Boolean, flag ? 1 : 0, null),
        sbyte whole => Whole(whole),
        byte whole => Whole(whole),
        short whole => Whole(whole),
        ushort whole => Whole(whole),
        int whole => Whole(whole),
        uint whole => Whole(whole),
        long whole => Whole(whole),
        nint whole => Whole(whole),
        ulong whole => Unsigned(whole),
        nuint whole => Unsigned(whole),
        float single => FromSingle(single),
        double number => FromDouble(number),
        decimal exact => FromDouble((double)exact),
        _ => new MeterTagValue(MeterTagKind.Object, 0, null, value),
    };

    public MeterTagValue Resolve() =>
        NeedsResolving ? new MeterTagValue(MeterTagKind.Object, 0, Convert.ToString(Reference, CultureInfo.InvariantCulture), Reference) : this;

    public bool Equals(MeterTagValue other) =>
        Kind == other.Kind
        && Bits == other.Bits
        && (Kind == MeterTagKind.Object ? Reference!.Equals(other.Reference) : string.Equals(Text, other.Text, StringComparison.Ordinal));

    public override bool Equals(object? obj) => obj is MeterTagValue other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Bits, Kind == MeterTagKind.Object ? Reference!.GetHashCode() : Text is null ? 0 : string.GetHashCode(Text, StringComparison.Ordinal));

    public JsonElement ToElement()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            switch (Kind)
            {
                case MeterTagKind.Null:
                    writer.WriteNullValue();
                    break;
                case MeterTagKind.Text:
                    writer.WriteStringValue(Text);
                    break;
                case MeterTagKind.Boolean:
                    writer.WriteBooleanValue(Bits != 0);
                    break;
                case MeterTagKind.Whole:
                    writer.WriteNumberValue(Bits);
                    break;
                case MeterTagKind.Unsigned:
                    writer.WriteNumberValue((ulong)Bits);
                    break;
                case MeterTagKind.NonFinite:
                    writer.WriteStringValue(Bits == 0 ? "NaN" : Bits > 0 ? "Infinity" : "-Infinity");
                    break;
                case MeterTagKind.Object:
                    writer.WriteStringValue(Text);
                    break;
                default:
                    writer.WriteNumberValue(BitConverter.Int64BitsToDouble(Bits));
                    break;
            }
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static MeterTagValue Whole(long value) => new(MeterTagKind.Whole, value, null);

    private static MeterTagValue Unsigned(ulong value) =>
        value <= long.MaxValue ? Whole((long)value) : new MeterTagValue(MeterTagKind.Unsigned, (long)value, null);

    private static MeterTagValue FromDouble(double value)
    {
        if (double.IsFinite(value))
        {
            return new MeterTagValue(MeterTagKind.Number, BitConverter.DoubleToInt64Bits(value), null);
        }

        return new MeterTagValue(MeterTagKind.NonFinite, double.IsNaN(value) ? 0 : double.IsPositiveInfinity(value) ? 1 : -1, null);
    }

    private static MeterTagValue FromSingle(float value)
    {
        if (!float.IsFinite(value))
        {
            return FromDouble(value);
        }

        Span<char> buffer = stackalloc char[SingleBufferLength];
        value.TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture);
        return FromDouble(double.Parse(buffer[..written], NumberStyles.Float, CultureInfo.InvariantCulture));
    }
}

internal static class MeterText
{
    public static bool IsWellFormed(string? text)
    {
        if (text is null)
        {
            return true;
        }

        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (!char.IsSurrogate(character))
            {
                index++;
                continue;
            }

            if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                index += 2;
                continue;
            }

            return false;
        }

        return true;
    }
}

internal sealed class MeterTagSet
{
    private readonly string[] keys;
    private readonly MeterTagValue[] values;
    private MetricTag[]? wire;

    public MeterTagSet(string[] keys, MeterTagValue[] values)
    {
        this.keys = keys;
        this.values = values;
        var hash = new HashCode();
        var cost = 0;
        for (var index = 0; index < keys.Length; index++)
        {
            MeterTagSetComparer.AddTo(ref hash, keys[index], values[index]);
            cost += MeterReportBuilder.TagOverheadBytes + (MeterReportBuilder.CharacterBytes * (keys[index].Length + values[index].TextLength));
        }

        Hash = hash.ToHashCode();
        Cost = cost;
    }

    public int Hash { get; }

    public int Cost { get; }

    public int Count => keys.Length;

    public bool Matches(MeterTagSet other)
    {
        if (other.keys.Length != keys.Length || other.Hash != Hash)
        {
            return false;
        }

        for (var index = 0; index < keys.Length; index++)
        {
            if (!string.Equals(keys[index], other.keys[index], StringComparison.Ordinal) || !values[index].Equals(other.values[index]))
            {
                return false;
            }
        }

        return true;
    }

    public bool Matches(MeterTagProbe probe)
    {
        if (probe.Tags.Length != keys.Length)
        {
            return false;
        }

        for (var index = 0; index < keys.Length; index++)
        {
            if (!string.Equals(keys[index], probe.Tags[index].Key, StringComparison.Ordinal) || !values[index].Equals(probe.Values[index]))
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<MetricTag> ToWire()
    {
        if (wire is not null)
        {
            return wire;
        }

        var tags = new MetricTag[keys.Length];
        for (var index = 0; index < keys.Length; index++)
        {
            tags[index] = new MetricTag(keys[index], values[index].ToElement());
        }

        wire = tags;
        return tags;
    }
}

internal readonly ref struct MeterTagProbe(ReadOnlySpan<KeyValuePair<string, object?>> tags, Span<MeterTagValue> values)
{
    public ReadOnlySpan<KeyValuePair<string, object?>> Tags { get; } = tags;

    public Span<MeterTagValue> Values { get; } = values;

    public bool ResolveObjects()
    {
        for (var index = 0; index < Values.Length; index++)
        {
            if (!Values[index].NeedsResolving)
            {
                continue;
            }

            var resolved = Values[index].Resolve();
            if (resolved.TextLength > MetricsWireLimits.MaxTagValueLength || !MeterText.IsWellFormed(resolved.Text))
            {
                return false;
            }

            Values[index] = resolved;
        }

        return true;
    }
}

internal sealed class MeterTagSetComparer : IEqualityComparer<MeterTagSet>, IAlternateEqualityComparer<MeterTagProbe, MeterTagSet>
{
    public static readonly MeterTagSetComparer Instance = new();

    public static void AddTo(ref HashCode hash, string key, MeterTagValue value)
    {
        hash.Add(key, StringComparer.Ordinal);
        hash.Add(value);
    }

    public static bool TryProbe(ReadOnlySpan<KeyValuePair<string, object?>> tags, Span<MeterTagValue> scratch, out MeterTagProbe probe)
    {
        probe = default;
        if (tags.Length > MetricsWireLimits.MaxTagsPerSet || scratch.Length < tags.Length)
        {
            return false;
        }

        var values = scratch[..tags.Length];
        for (var index = 0; index < tags.Length; index++)
        {
            var key = tags[index].Key;
            if (key is null || key.Length > MetricsWireLimits.MaxTagKeyLength || key == MetricsWireLimits.ReservedTagKey || !MeterText.IsWellFormed(key))
            {
                return false;
            }

            var value = MeterTagValue.From(tags[index].Value);
            if (value.TextLength > MetricsWireLimits.MaxTagValueLength || !MeterText.IsWellFormed(value.Text))
            {
                return false;
            }

            values[index] = value;
        }

        probe = new MeterTagProbe(tags, values);
        return true;
    }

    public bool Equals(MeterTagSet? x, MeterTagSet? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.Matches(y));

    public int GetHashCode(MeterTagSet obj) => obj.Hash;

    public bool Equals(MeterTagProbe alternate, MeterTagSet other) => other.Matches(alternate);

    public int GetHashCode(MeterTagProbe alternate)
    {
        var hash = new HashCode();
        for (var index = 0; index < alternate.Tags.Length; index++)
        {
            AddTo(ref hash, alternate.Tags[index].Key, alternate.Values[index]);
        }

        return hash.ToHashCode();
    }

    public MeterTagSet Create(MeterTagProbe alternate)
    {
        var keys = new string[alternate.Tags.Length];
        var values = new MeterTagValue[alternate.Tags.Length];
        for (var index = 0; index < keys.Length; index++)
        {
            keys[index] = alternate.Tags[index].Key;
            values[index] = alternate.Values[index].Resolve();
        }

        return new MeterTagSet(keys, values);
    }
}
