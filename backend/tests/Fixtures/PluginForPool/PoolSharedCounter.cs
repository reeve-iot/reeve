namespace PluginForPool;

public static class PoolSharedCounter
{
    private static int value;

    public static int Next() => Interlocked.Increment(ref value);
}
