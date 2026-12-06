namespace PluginForPool;

public sealed class PoolTypeRefusingRegistration : IComparable
{
    public PoolTypeRefusingRegistration() => throw new InvalidOperationException("registration refused");

    public int CompareTo(object? obj) => 0;
}
