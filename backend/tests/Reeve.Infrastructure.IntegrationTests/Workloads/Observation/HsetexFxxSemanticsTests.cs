using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class HsetexFxxSemanticsTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private readonly RedisContainerFixture _redis = redis;

    private RedisKey Cur => ObservationKeys.Cur(Instance);

    private Task<RedisResult> FxxAsync(params string[] fieldsAndValues) =>
        Db.ExecuteAsync("HSETEX", [(string)Cur!, "FXX", "FIELDS", (fieldsAndValues.Length / 2).ToString(), .. fieldsAndValues]);

    [Fact]
    public async Task A_missing_field_refuses_the_whole_write_and_sets_none()
    {
        await Db.HashSetAsync(Cur, [new("a", "1"), new("b", "1")]);

        var refused = await FxxAsync("a", "2", "missing", "2", "b", "2");

        ((long)refused).Should().Be(0);
        (await Db.HashGetAsync(Cur, ["a", "b", "missing"])).Select(v => (string?)v).Should().Equal("1", "1", null);

        var accepted = await FxxAsync("a", "3", "b", "3");

        ((long)accepted).Should().Be(1);
        (await Db.HashGetAsync(Cur, ["a", "b"])).Select(v => (string?)v).Should().Equal("3", "3");
    }

    [Fact]
    public async Task A_missing_key_is_refused_and_not_created()
    {
        var refused = await FxxAsync("a", "1");

        ((long)refused).Should().Be(0);
        (await Db.KeyExistsAsync(Cur)).Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_write_does_not_abort_another_clients_transaction_but_an_accepted_one_does()
    {
        await Db.HashSetAsync(Cur, [new("a", "1")]);
        var probe = (string)ObservationKeys.Probe(Instance)!;
        using var raw = await RawClientAsync();

        await raw.CommandAsync("WATCH " + (string)Cur!);
        ((long)await FxxAsync("missing", "1")).Should().Be(0);
        await raw.CommandAsync("MULTI");
        await raw.CommandAsync($"SET {probe} 1");
        var survived = await raw.CommandAsync("EXEC");
        await Db.KeyDeleteAsync(probe);

        survived.Should().Be("*1\r\n+OK\r\n", "a refused FXX writes nothing, so the watched key is untouched");

        await raw.CommandAsync("WATCH " + (string)Cur!);
        ((long)await FxxAsync("a", "2")).Should().Be(1);
        await raw.CommandAsync("MULTI");
        await raw.CommandAsync($"SET {probe} 1");
        var aborted = await raw.CommandAsync("EXEC");

        aborted.Should().Be("*-1\r\n", "control: an accepted FXX does trip the watch");
        (await Db.KeyExistsAsync(probe)).Should().BeFalse();
    }

    private async Task<RawClient> RawClientAsync()
    {
        var client = new TcpClient();
        await client.ConnectAsync(_redis.Host, _redis.Port);
        return new RawClient(client);
    }

    private sealed class RawClient(TcpClient client) : IDisposable
    {
        private readonly NetworkStream _stream = client.GetStream();

        public async Task<string> CommandAsync(string command)
        {
            await _stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"));
            var buffer = new byte[4096];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await _stream.ReadAsync(buffer, timeout.Token);
            return Encoding.ASCII.GetString(buffer, 0, read);
        }

        public void Dispose() => client.Dispose();
    }
}
