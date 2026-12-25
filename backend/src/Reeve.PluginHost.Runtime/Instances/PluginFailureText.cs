namespace Reeve.PluginHost.Instances;

internal static class PluginFailureText
{
    public static string Describe(Exception exception)
    {
        var cause = exception.GetBaseException();
        return cause is FileNotFoundException or FileLoadException or BadImageFormatException ? DescribeLoadFailure(cause)
            : exception is INamedFailure { IsNameGeneral: true } ? exception.Message
            : $"{NameOf(exception)}: {exception.Message}";
    }

    public static string NameOf(Exception exception) => exception is INamedFailure named ? named.Name : exception.GetType().Name;

    public static string MessageOf(Exception exception)
    {
        var cause = exception.GetBaseException();
        return cause is FileNotFoundException or FileLoadException or BadImageFormatException
            ? DescribeLoadFailure(cause)
            : exception.Message;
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
