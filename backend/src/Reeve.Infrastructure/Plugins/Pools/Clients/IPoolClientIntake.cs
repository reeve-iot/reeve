namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolClientIntake
{
    void Offer(IReadOnlyDictionary<string, string> tokenHashes);
}
