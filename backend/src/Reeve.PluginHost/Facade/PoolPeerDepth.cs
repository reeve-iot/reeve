namespace Reeve.PluginHost.Facade;

internal static class PoolPeerDepth
{
    private static readonly AsyncLocal<int> Depth = new();

    public static int Current => Depth.Value;

    public static IDisposable Enter(int depth)
    {
        var previous = Depth.Value;
        Depth.Value = depth;
        return new Restore(previous);
    }

    private sealed class Restore(int previous) : IDisposable
    {
        public void Dispose() => Depth.Value = previous;
    }
}
