using System.Globalization;

namespace Reeve.Application.Abstractions;

public static class EnumGuards
{
    public static TEnum EnsureDefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"'{value}' is not a defined value of enum '{typeof(TEnum).Name}'.");
        }

        return value;
    }

    public static TEnum EnsureDefinedFlags<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (typeof(TEnum).GetCustomAttributes(typeof(FlagsAttribute), inherit: false).Length == 0)
        {
            throw new ArgumentException(
                $"Enum '{typeof(TEnum).Name}' is not a [Flags] enum; use {nameof(EnsureDefined)} instead.",
                paramName);
        }

        ulong mask = 0;
        foreach (var declared in Enum.GetValues<TEnum>())
        {
            mask |= ToRawBits(declared);
        }

        var raw = ToRawBits(value);
        if ((raw & ~mask) != 0)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"'{value}' contains bits that are not declared flags of enum '{typeof(TEnum).Name}'.");
        }

        return value;
    }

    private static ulong ToRawBits<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var underlying = Enum.GetUnderlyingType(typeof(TEnum));
        return Type.GetTypeCode(underlying) switch
        {
            TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64 =>
                Convert.ToUInt64(value, CultureInfo.InvariantCulture),
            _ => unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        };
    }

    public static TEnum ParseDefined<TEnum>(string value, string paramName, bool ignoreCase = true)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                $"A non-empty value is required for enum '{typeof(TEnum).Name}'.",
                paramName);
        }

        var trimmed = value.Trim();

        if (IsNumericToken(trimmed))
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"'{value}' is a numeric value; a symbolic member name of enum '{typeof(TEnum).Name}' is required.");
        }

        if (!Enum.TryParse<TEnum>(trimmed, ignoreCase, out var parsed))
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                $"'{value}' is not a defined value of enum '{typeof(TEnum).Name}'.");
        }

        return EnsureDefined(parsed, paramName);
    }

    private static bool IsNumericToken(string value)
    {
        var start = value.Length > 0 && (value[0] == '+' || value[0] == '-') ? 1 : 0;
        if (start >= value.Length)
        {
            return false;
        }

        for (var i = start; i < value.Length; i++)
        {
            var c = value[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }
}
