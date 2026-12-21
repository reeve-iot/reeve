using System.Net;
using AwesomeAssertions;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolBackendClientTests
{
    private static readonly Uri Backend = new("https://backend.example/base");

    [Fact]
    public async Task A_401_ends_the_process_with_the_revoked_token_exit_and_surfaces_as_a_revoked_token()
    {
        var exits = new List<int>();
        var client = ClientAnswering(HttpStatusCode.Unauthorized, exits);

        var call = () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None);

        await call.Should().ThrowAsync<PoolTokenRevokedException>();
        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public async Task After_a_401_no_further_request_is_sent_and_every_later_call_surfaces_as_a_revoked_token_without_a_second_exit()
    {
        var exits = new List<int>();
        var handler = new AnsweringHandler(HttpStatusCode.Unauthorized, string.Empty);
        var client = new PoolBackendClient(new HttpClient(handler), Backend, "rpt_secret", exits.Add);
        var first = () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None);
        await first.Should().ThrowAsync<PoolTokenRevokedException>();

        var later = new Func<Task>[]
        {
            () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None),
            () => client.PostAsync(PoolClusterRoutes.MembershipCleanup, new CleanupRequest(DateTimeOffset.UnixEpoch), PoolClusterJson.Default.CleanupRequest, CancellationToken.None),
            () => client.PostOrConflictAsync(PoolClusterRoutes.StorageWrite, new GrainStateClearRequest("t", "g", null), PoolClusterJson.Default.GrainStateClearRequest, CancellationToken.None),
        };
        foreach (var call in later)
        {
            await call.Should().ThrowAsync<PoolTokenRevokedException>();
        }

        handler.Requests.Should().ContainSingle();
        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Any_other_failure_surfaces_as_an_exception_for_Orleans_to_retry_and_does_not_end_the_process(HttpStatusCode status)
    {
        var exits = new List<int>();
        var client = ClientAnswering(status, exits);

        var call = () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None);

        (await call.Should().ThrowAsync<PoolBackendException>()).Which.Status.Should().Be(status);
        exits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_409_is_returned_as_a_conflict_and_does_not_end_the_process()
    {
        var exits = new List<int>();
        var client = ClientAnswering(HttpStatusCode.Conflict, exits, "{\"storedETag\":\"1\",\"currentETag\":\"2\"}");

        var reply = await client.PostOrConflictAsync(PoolClusterRoutes.StorageWrite, new GrainStateClearRequest("t", "g", null), PoolClusterJson.Default.GrainStateClearRequest, CancellationToken.None);

        reply.Should().BeOfType<PoolBackendReply.Conflicted>();
        reply.Read(PoolClusterJson.Default.GrainStateConflict).Should().Be(new GrainStateConflict("1", "2"));
        exits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_409_where_no_conflict_is_possible_is_an_exception_and_not_a_success()
    {
        var exits = new List<int>();
        var client = ClientAnswering(HttpStatusCode.Conflict, exits);

        var call = () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None);

        (await call.Should().ThrowAsync<PoolBackendException>()).Which.Status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_400_is_a_rejection_that_names_the_detail_and_does_not_end_the_process()
    {
        var exits = new List<int>();
        var client = ClientAnswering(HttpStatusCode.BadRequest, exits, "the silo address is not a silo address");

        var call = () => client.PostAsync(PoolClusterRoutes.MembershipReadAll, CancellationToken.None);

        (await call.Should().ThrowAsync<PoolBackendRejectedException>()).Which.Message.Should().Contain("the silo address is not a silo address");
        exits.Should().BeEmpty();
    }

    [Fact]
    public async Task A_success_is_returned_with_its_body_and_the_request_carries_the_token_and_the_backend_path()
    {
        var exits = new List<int>();
        var handler = new AnsweringHandler(HttpStatusCode.OK, "{\"applied\":true}");
        var client = new PoolBackendClient(new HttpClient(handler), Backend, "rpt_secret", exits.Add);

        var reply = await client.PostAsync(
            PoolClusterRoutes.MembershipUpdate,
            new CleanupRequest(DateTimeOffset.UnixEpoch),
            PoolClusterJson.Default.CleanupRequest,
            CancellationToken.None);

        reply.Should().BeOfType<PoolBackendReply.Succeeded>();
        reply.Read(PoolClusterJson.Default.RowWriteResult).Applied.Should().BeTrue();
        handler.Requests.Should().ContainSingle().Which.RequestUri.Should().Be(new Uri("https://backend.example/base" + PoolClusterRoutes.MembershipUpdate));
        handler.Authorizations.Should().Equal("Bearer rpt_secret");
        exits.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ws://backend.example:8080/base", "http://backend.example:8080/base")]
    [InlineData("wss://backend.example/base", "https://backend.example/base")]
    public void The_backend_url_is_the_pool_url_with_the_http_scheme(string poolUrl, string expected)
    {
        var read = PoolConnectSettings.TryRead(
            name => name switch
            {
                PoolConnectSettings.PoolIdVariable => "garage",
                PoolConnectSettings.UrlVariable => poolUrl,
                PoolConnectSettings.TokenVariable => "rpt_token",
                PoolConnectSettings.FilesDirectoryVariable => "/var/lib/reeve-pool",
                PoolSiloEndpointSettings.SiloPortVariable => "11111",
                PoolSiloEndpointSettings.GatewayPortVariable => "30000",
                PoolHealthSettings.PortVariable => "8080",
                _ => null,
            },
            _ => null,
            out var settings,
            out _);

        read.Should().BeTrue();
        settings!.Url.Should().Be(new Uri(expected));
    }

    private static PoolBackendClient ClientAnswering(HttpStatusCode status, List<int> exits, string body = "") =>
        new(new HttpClient(new AnsweringHandler(status, body)), Backend, "rpt_secret", exits.Add);

    private sealed class AnsweringHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string?> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Authorizations.Add(request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
