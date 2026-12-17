using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolClient : IAsyncDisposable
{
    IClusterClient Client { get; }

    PoolClientStatus Status { get; }

    DateTimeOffset CertificateNotAfter { get; }

    DateTimeOffset AuthorityNotAfter { get; }
}
