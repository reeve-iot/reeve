using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

internal sealed class FakeRemoteOAuthContexts : IRemoteOAuthRefreshContexts
{
    private int reads;

    public OAuthRefreshContext? Answer { get; set; }

    public bool Pooled { get; set; }

    public bool RunsInPool(Guid pluginInstanceId) => Pooled;

    public int Reads => Volatile.Read(ref reads);

    public Task<OAuthRefreshContext?> ReadAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref reads);
        return Task.FromResult(Answer);
    }
}
