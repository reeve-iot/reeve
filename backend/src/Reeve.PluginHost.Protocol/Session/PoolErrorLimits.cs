namespace Reeve.PluginHost.Protocol.Session;

internal static class PoolErrorLimits
{
    public static string Cut(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length];
    }

    public static string CutCode(string code) =>
        Cut(code.Replace("\r", "\\r").Replace("\n", "\\n"), PoolCallLimits.MaxErrorCodeLength);

    public static Dictionary<string, string>? CutData(IReadOnlyDictionary<string, string>? data)
    {
        if (data is null || data.Count == 0)
        {
            return null;
        }

        var cut = new Dictionary<string, string>();
        foreach (var (key, value) in data)
        {
            if (cut.Count == PoolCallLimits.MaxErrorDataEntries)
            {
                break;
            }

            if (value is not null)
            {
                cut.TryAdd(Cut(key, PoolCallLimits.MaxErrorDataKeyLength), Cut(value, PoolCallLimits.MaxErrorDataValueLength));
            }
        }

        return cut.Count == 0 ? null : cut;
    }
}
