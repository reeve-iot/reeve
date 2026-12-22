namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginLayerStaging : IDisposable
{
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("reeve-plugin-install-").FullName;

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
