namespace Reeve.PluginPackaging.Loading;

internal static class PluginExceptionText
{
    public const int MaxMessageLength = 2048;

    public static string MessageOf(Exception exception)
    {
        var cause = exception.GetBaseException();
        return cause is FileNotFoundException or FileLoadException or BadImageFormatException
            ? DescribeLoadFailure(cause)
            : exception.Message;
    }

    public static string Cut(string text)
    {
        if (text.Length <= MaxMessageLength)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[MaxMessageLength - 1]) ? MaxMessageLength - 1 : MaxMessageLength;
        return text[..length];
    }

    private static string DescribeLoadFailure(Exception cause)
    {
        var fileName = cause switch
        {
            FileNotFoundException notFound => notFound.FileName,
            FileLoadException load => load.FileName,
            BadImageFormatException badImage => badImage.FileName,
            _ => null,
        };
        var type = cause.GetType().Name;
        fileName ??= Quoted(cause.Message);
        return string.IsNullOrWhiteSpace(fileName) ? type : $"{type}: {SimpleName(fileName)}";
    }

    private static string? Quoted(string message)
    {
        var start = message.IndexOf('\'', StringComparison.Ordinal);
        var end = start < 0 ? -1 : message.LastIndexOf('\'');
        return end > start ? message[(start + 1)..end] : null;
    }

    private static string SimpleName(string fileName)
    {
        var separator = fileName.LastIndexOfAny(['/', '\\']);
        if (separator >= 0)
        {
            return fileName[(separator + 1)..];
        }

        var comma = fileName.IndexOf(',', StringComparison.Ordinal);
        return (comma >= 0 ? fileName[..comma] : fileName).Trim();
    }
}
