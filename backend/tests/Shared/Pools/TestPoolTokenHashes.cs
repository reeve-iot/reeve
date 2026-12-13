using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Tests.Shared;

internal static class TestPoolTokenHashes
{
    public static readonly string Hash = PoolTokens.Hash(PoolTokens.Prefix + new string('t', 43));

    public static Task<string?> Current(CancellationToken cancellationToken) => Task.FromResult<string?>(Hash);
}
