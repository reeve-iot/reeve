namespace Reeve.PluginHost.Protocol.Python;

public static class PythonMirror
{
    public const string Rule = "must be the http or https address of a directory that holds SHA256SUMS and the archives it names, without a user name, a password, a query or a fragment";

    public static bool TryRead(string? text, out Uri? address)
    {
        address = null;
        return string.IsNullOrEmpty(text)
            || (Uri.TryCreate(text, UriKind.Absolute, out address) && address is { Scheme: "http" or "https", UserInfo: "", Query: "", Fragment: "" });
    }
}
