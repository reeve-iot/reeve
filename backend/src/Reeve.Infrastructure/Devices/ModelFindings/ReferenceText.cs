namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class ReferenceText
{
    public static string Compose(params string[] parts) => string.Join(':', parts.Select(Escape));

    public static string Escape(string text)
    {
        if (text.IndexOfAny(['%', ':', '#', '>', '/']) < 0) return text;
        var builder = new System.Text.StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (character is '%' or ':' or '#' or '>' or '/') builder.Append('%').Append(((int)character).ToString("X2"));
            else builder.Append(character);
        }
        return builder.ToString();
    }
}
