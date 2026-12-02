namespace Reeve.Infrastructure.Plugins;

internal static class PeerCallDepth
{
    public const int Max = 8;

    private static readonly AsyncLocal<int> Depth = new();

    public static int Current => Depth.Value;

    public static IDisposable Enter(int depth)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(depth);
        var previous = Depth.Value;
        Depth.Value = depth;
        return new Restore(previous);
    }

    private sealed class Restore(int previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Depth.Value = previous;
            }
        }
    }
}
