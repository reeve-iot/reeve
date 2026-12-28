namespace Reeve.Domain;

public static class BoundedText
{
    public static string Cap(string value, int limit)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= limit) return value;
        var end = limit > 0 && char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit;
        return value[..end];
    }
}
