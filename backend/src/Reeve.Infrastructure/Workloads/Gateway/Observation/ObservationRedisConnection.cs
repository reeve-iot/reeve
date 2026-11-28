using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationRedisConnection : IDisposable
{
    private readonly Lazy<IConnectionMultiplexer> _multiplexer;
    private readonly bool _owned;

    public ObservationRedisConnection(IOptions<RedisOptions> options)
    {
        _multiplexer = new Lazy<IConnectionMultiplexer>(() =>
        {
            return ReeveRedisConfiguration.Connect(options.Value.ConnectionString, abortOnConnectFail: false);
        });
        _owned = true;
    }

    internal ObservationRedisConnection(IConnectionMultiplexer multiplexer)
    {
        _multiplexer = new Lazy<IConnectionMultiplexer>(multiplexer);
        _owned = false;
    }

    public IDatabase Database => _multiplexer.Value.GetDatabase();

    public IConnectionMultiplexer Multiplexer => _multiplexer.Value;

    public bool IsConnectionCreated => _multiplexer.IsValueCreated;

    public void Dispose()
    {
        if (_owned && _multiplexer.IsValueCreated) _multiplexer.Value.Dispose();
    }
}
