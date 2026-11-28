namespace Reeve.Infrastructure.Plugins;

internal sealed class StripedAsyncLock
{
    private readonly SemaphoreSlim[] _stripes;

    internal StripedAsyncLock(int stripeCount = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stripeCount);
        _stripes = Enumerable.Range(0, stripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    }

    internal int Count => _stripes.Length;

    internal SemaphoreSlim For(string sourceId) =>
        _stripes[(StringComparer.Ordinal.GetHashCode(sourceId) & int.MaxValue) % _stripes.Length];
}
