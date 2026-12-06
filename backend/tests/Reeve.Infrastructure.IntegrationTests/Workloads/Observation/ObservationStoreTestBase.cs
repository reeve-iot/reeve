using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

public abstract class ObservationStoreTestBase : IAsyncLifetime
{
    protected const long MiB = WorkloadObservationReplicationOptions.MiB;
    private readonly RedisContainerFixture _redisFixture;
    protected IConnectionMultiplexer Multiplexer = null!;
    protected RedisObservationStore Store = null!;
    protected readonly Guid Instance = Guid.NewGuid();
    private readonly List<IConnectionMultiplexer> _otherMultiplexers = [];

    protected ObservationStoreTestBase(RedisContainerFixture redisFixture) => _redisFixture = redisFixture;

    protected virtual int? OwnDatabase => null;

    public async ValueTask InitializeAsync()
    {
        Multiplexer = await ConnectAsync();
        Store = new RedisObservationStore(Multiplexer, ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);
        await EmptyOwnDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await Db.KeyDeleteAsync(ObservationKeys.All(Instance));
        await Db.SetRemoveAsync(ObservationKeys.Instances, Instance.ToString("N"));
        await EmptyOwnDatabaseAsync();
        foreach (var other in _otherMultiplexers) other.Dispose();
        Multiplexer.Dispose();
    }

    protected Task<IConnectionMultiplexer> ConnectAsync() =>
        OwnDatabase is { } database ? _redisFixture.ConnectAsync(database) : _redisFixture.ConnectAsync();

    protected ConfigurationOptions Configuration(params string[] extraEndpoints)
    {
        var config = ConfigurationOptions.Parse(_redisFixture.ConnectionString);
        config.AbortOnConnectFail = false;
        if (OwnDatabase is { } database) config.DefaultDatabase = database;
        foreach (var endpoint in extraEndpoints) config.EndPoints.Add(endpoint);
        if (extraEndpoints.Length > 0) config.ConnectTimeout = 1000;
        return config;
    }

    protected async Task<RedisObservationStore> OtherReplicaStoreAsync() =>
        new(await OtherConnectionAsync(), ObservationTestTelemetry.Metrics(), NullLogger<RedisObservationStore>.Instance);

    protected async Task<IConnectionMultiplexer> OtherConnectionAsync()
    {
        var multiplexer = await ConnectAsync();
        _otherMultiplexers.Add(multiplexer);
        return multiplexer;
    }

    protected T Owned<T>(T multiplexer) where T : IConnectionMultiplexer
    {
        _otherMultiplexers.Add(multiplexer);
        return multiplexer;
    }

    private async Task EmptyOwnDatabaseAsync()
    {
        if (OwnDatabase is null) return;
        var server = Multiplexer.GetServer(Multiplexer.GetEndPoints()[0]);
        var keys = new List<RedisKey>();
        await foreach (var key in server.KeysAsync(Db.Database, "reeve:workload:obs:*", 1000)) keys.Add(key);
        if (keys.Count > 0) await Db.KeyDeleteAsync([.. keys]);
    }

    protected IDatabase Db => Multiplexer.GetDatabase();

    protected Task<StreamEntry[]> EntriesAsync() => Db.StreamRangeAsync(ObservationKeys.Stream(Instance));

    protected async Task<long> MeasuredBytesAsync()
    {
        var stream = await Db.ExecuteAsync("MEMORY", "USAGE", (string)ObservationKeys.Stream(Instance)!, "SAMPLES", "0");
        var checkpoint = await Db.HashGetAsync(ObservationKeys.Checkpoint(Instance), "bytes");
        return (stream.IsNull ? 0 : (long)stream) + (checkpoint.IsNull ? 0 : (long)checkpoint);
    }

    protected async Task<long> CommandCallsAsync(string command)
    {
        var config = Configuration();
        config.AllowAdmin = true;
        using var admin = await ConnectionMultiplexer.ConnectAsync(config);
        var stats = (await admin.GetServer(admin.GetEndPoints()[0]).InfoAsync("commandstats")).SelectMany(g => g)
            .FirstOrDefault(p => p.Key == $"cmdstat_{command}").Value;
        var calls = stats?.Split(',').Select(part => part.Split('=')).FirstOrDefault(kv => kv[0] == "calls");
        return calls is null ? 0 : long.Parse(calls[1], CultureInfo.InvariantCulture);
    }

    protected static ObservationEntry Data(long q, int payloadBytes = 16, string kind = "k") =>
        new(q, kind, $"m{q}", 1_726_531_200_000 + q, ObservationDrop.None, Encoding.UTF8.GetBytes(new string('x', payloadBytes)));

    protected static ObservationEntry Dropped(long q, ObservationDrop reason) =>
        new(q, "k", $"m{q}", 1_726_531_200_000 + q, reason, Payload: null);

    protected static string Field(StreamEntry entry, string name) => (string)entry[name]!;
}
