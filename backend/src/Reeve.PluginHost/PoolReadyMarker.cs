namespace Reeve.PluginHost;

internal sealed class PoolReadyMarker(string path)
{
    public string Path { get; } = path;

    public IDisposable Raise()
    {
        File.WriteAllBytes(Path, []);
        return new Raised(this);
    }

    public void Lower() => File.Delete(Path);

    private sealed class Raised(PoolReadyMarker marker) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                marker.Lower();
            }
        }
    }
}
