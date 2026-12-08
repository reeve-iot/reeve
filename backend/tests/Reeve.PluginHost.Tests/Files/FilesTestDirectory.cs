namespace Reeve.PluginHost.Tests.Files;

internal sealed class FilesTestDirectory : IDisposable
{
    public FilesTestDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "pool-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Combine(params string[] parts) => Path.Combine([Root, .. parts]);

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
