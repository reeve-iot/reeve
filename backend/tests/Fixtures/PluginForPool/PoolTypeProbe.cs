namespace PluginForPool;

public sealed class PoolTypeProbe : IServiceProvider
{
    private static int answers;

    private readonly Guid objectId = Guid.NewGuid();

    public object? GetService(Type serviceType) => $"{Interlocked.Increment(ref answers)}:{objectId:N}";
}
