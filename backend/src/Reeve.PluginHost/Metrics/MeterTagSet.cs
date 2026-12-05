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
}

internal readonly record struct MeterTagValue(MeterTagKind Kind, long Bits, string? Text)
{
    public int TextLength => Text?.Length ?? 0;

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
        _ => new MeterTagValue(MeterTagKind.Text, 0, Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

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

    private static MeterTagValue FromDouble(double value) =>
        double.IsFinite(value)
            ? new MeterTagValue(MeterTagKind.Number, BitConverter.DoubleToInt64Bits(value), null)
            : new MeterTagValue(MeterTagKind.Text, 0, value.ToString(CultureInfo.InvariantCulture));

    private static MeterTagValue FromSingle(float value) =>
        float.IsFinite(value)
            ? FromDouble(double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture))
            : new MeterTagValue(MeterTagKind.Text, 0, value.ToString(CultureInfo.InvariantCulture));
}

internal static class MeterText
{
    public static bool IsWellFormed(string? text)
    {
        if (text is null)
        {
            return true;
        }

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (!char.IsSurrogate(character))
            {
                continue;
            }

            if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                index++;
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
            if (!string.Equals(keys[index], other.keys[index], StringComparison.Ordinal) || values[index] != other.values[index])
            {
                return false;
            }
        }

        return true;
    }

    public bool Matches(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length != keys.Length)
        {
            return false;
        }

        for (var index = 0; index < keys.Length; index++)
        {
            if (!string.Equals(keys[index], tags[index].Key, StringComparison.Ordinal) || values[index] != MeterTagValue.From(tags[index].Value))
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

internal sealed class MeterTagSetComparer : IEqualityComparer<MeterTagSet>, IAlternateEqualityComparer<ReadOnlySpan<KeyValuePair<string, object?>>, MeterTagSet>
{
    public static readonly MeterTagSetComparer Instance = new();

    public static void AddTo(ref HashCode hash, string key, MeterTagValue value)
    {
        hash.Add(key, StringComparer.Ordinal);
        hash.Add(value.Kind);
        hash.Add(value.Bits);
        hash.Add(value.Text, StringComparer.Ordinal);
    }

    public static bool Fits(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length > MetricsWireLimits.MaxTagsPerSet)
        {
            return false;
        }

        foreach (var tag in tags)
        {
            if (tag.Key is null || tag.Key.Length > MetricsWireLimits.MaxTagKeyLength || !MeterText.IsWellFormed(tag.Key))
            {
                return false;
            }

            var value = MeterTagValue.From(tag.Value);
            if (value.TextLength > MetricsWireLimits.MaxTagValueLength || !MeterText.IsWellFormed(value.Text))
            {
                return false;
            }
        }

        return true;
    }

    public bool Equals(MeterTagSet? x, MeterTagSet? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.Matches(y));

    public int GetHashCode(MeterTagSet obj) => obj.Hash;

    public bool Equals(ReadOnlySpan<KeyValuePair<string, object?>> alternate, MeterTagSet other) => other.Matches(alternate);

    public int GetHashCode(ReadOnlySpan<KeyValuePair<string, object?>> alternate)
    {
        var hash = new HashCode();
        foreach (var tag in alternate)
        {
            AddTo(ref hash, tag.Key, MeterTagValue.From(tag.Value));
        }

        return hash.ToHashCode();
    }

    public MeterTagSet Create(ReadOnlySpan<KeyValuePair<string, object?>> alternate)
    {
        var keys = new string[alternate.Length];
        var values = new MeterTagValue[alternate.Length];
        for (var index = 0; index < alternate.Length; index++)
        {
            keys[index] = alternate[index].Key;
            values[index] = MeterTagValue.From(alternate[index].Value);
        }

        return new MeterTagSet(keys, values);
    }
}
