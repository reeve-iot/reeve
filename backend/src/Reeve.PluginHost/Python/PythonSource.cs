namespace Reeve.PluginHost.Python;

internal sealed record PythonSource(Uri? Mirror)
{
    private const string ListName = "SHA256SUMS";
    private const string Upstream = "https://github.com/astral-sh/python-build-standalone/releases";

    public Uri List => new(Mirror is null ? $"{Upstream}/latest/download/{ListName}" : InMirror(ListName));

    public Uri AddressOf(PythonArchive archive)
    {
        var name = Uri.EscapeDataString(archive.File);
        return new Uri(Mirror is null ? $"{Upstream}/download/{archive.Build.Release}/{name}" : InMirror(name));
    }

    private string InMirror(string name) => $"{Mirror!.GetLeftPart(UriPartial.Path).TrimEnd('/')}/{name}";
}
