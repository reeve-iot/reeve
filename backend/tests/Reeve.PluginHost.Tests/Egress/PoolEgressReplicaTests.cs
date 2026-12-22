using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Egress.LoopbackHttpServer;

namespace Reeve.PluginHost.Tests.Egress;

public sealed class PoolEgressReplicaTests
{
    [Fact]
    public async Task The_next_request_goes_through_the_proxy_of_the_next_replica_after_one_left()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok("hello"));
        await using var second = new RecordingSocksServer(_ => SocksAnswer.Relay(http.EndPoint));
        var replicas = new OneReplica();
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint), proxyHost: string.Empty, replicas: replicas);
        using var client = rig.Egress.CreateHttpClient();

        replicas.Address = $"127.0.0.1:{rig.Socks.Port}";
        await GetAsync(client, http);
        replicas.Address = $"127.0.0.1:{second.Port}";
        await GetAsync(client, http);

        (await rig.Socks.WaitForConnectionsAsync(1)).Should().ContainSingle();
        (await second.WaitForConnectionsAsync(1)).Should().ContainSingle().Which.Username.Should().Be(EgressRig.Username);
    }

    [Fact]
    public async Task Without_a_live_replica_the_request_fails_and_never_goes_out_directly()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok("hello"));
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint), proxyHost: string.Empty, replicas: new OneReplica());
        using var client = rig.Egress.CreateHttpClient();

        var get = () => GetAsync(client, http);

        (await get.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().StartWith("No backend replica with an egress proxy is reachable");
        http.Requests.Should().BeEmpty();
    }

    private static Task<string> GetAsync(HttpClient client, LoopbackHttpServer http) =>
        Guarded.For(client.GetStringAsync($"http://127.0.0.1:{http.Port}/", TestContext.Current.CancellationToken), "the response");

    private sealed class OneReplica : IHostReplicas
    {
        public string? Address { get; set; }

        public bool Complete => true;

        public IReadOnlyList<LiveReplica> Live => For(Guid.Empty) is { } live ? [live] : [];

        public LiveReplica? For(Guid instanceId, LiveReplica? except = null) => Address is null ? null : new LiveReplica(Address, "incarnation", Address, null!);

        public LiveReplica? Find(string replicaId) => null;

        public void Unreachable(LiveReplica replica)
        {
        }

        public Task ReadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
