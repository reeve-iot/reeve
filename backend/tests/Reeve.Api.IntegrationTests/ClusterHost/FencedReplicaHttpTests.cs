using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class FencedReplicaHttpTests(ReeveApiFactory factory)
{
    private static readonly TimeSpan Wait = FencedReplica.Wait;

    [Fact]
    public async Task A_fenced_replica_answers_503_before_authentication_with_the_security_headers_and_still_serves_its_exempt_endpoints()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        var defaultUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = Guid.Empty;
        try
        {
            using var serving = await replica.Client.GetAsync("/api/rooms");
            serving.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            await replica.FenceAsync();

            using var fenced = await replica.Client.GetAsync("/api/rooms");
            fenced.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ErrorCodeAsync(fenced)).Should().Be("replica_fenced");
            fenced.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
            fenced.Headers.Contains("Content-Security-Policy").Should().BeTrue("the security headers run ahead of the cluster middleware");

            using var live = await replica.Client.GetAsync("/health/live");
            using var loginOptions = await replica.Client.GetAsync("/api/auth/login-options");
            live.StatusCode.Should().Be(HttpStatusCode.OK);
            loginOptions.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
        }
    }

    [Fact]
    public async Task The_fenced_envelope_is_problem_json_with_status_title_trace_id_a_top_level_error_code_and_retry_after()
    {
        await factory.ResetDatabaseAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        await replica.FenceAsync();

        using var response = await replica.Client.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Headers.RetryAfter?.Delta.Should().BeGreaterThan(TimeSpan.Zero);
        var body = (await ReadAsync(response)).RootElement;
        body.GetProperty("status").GetInt32().Should().Be(503);
        body.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("errorCode").GetString().Should().Be("replica_fenced");
    }

    [Fact]
    public async Task A_commit_refused_mid_request_answers_503_write_refused_and_one_after_an_appended_entry_202_write_unconfirmed_in_the_envelope()
    {
        await factory.ResetDatabaseAsync();
        var probe = new ClusterWriteProbe();
        await using var replica = await FencedReplica.StartServingAsync(factory, services =>
        {
            services.AddSingleton(probe);
            services.AddControllers().AddApplicationPart(typeof(ClusterWriteProbeController).Assembly);
        });

        var refused = replica.Client.PostAsync("/test-cluster/write/refused?commitsBeforeGate=0", content: null);
        var unconfirmed = replica.Client.PostAsync("/test-cluster/write/unconfirmed?commitsBeforeGate=1", content: null);
        await probe.Entered("refused").WaitAsync(Wait);
        await probe.Entered("unconfirmed").WaitAsync(Wait);
        await replica.FenceAsync();
        probe.Release();

        using var refusedResponse = await refused.WaitAsync(Wait);
        using var unconfirmedResponse = await unconfirmed.WaitAsync(Wait);

        refusedResponse.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        refusedResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await ErrorCodeAsync(refusedResponse)).Should().Be("write_refused");
        unconfirmedResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        unconfirmedResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var body = (await ReadAsync(unconfirmedResponse)).RootElement;
        body.GetProperty("errorCode").GetString().Should().Be("write_unconfirmed");
        body.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await ReadAsync(response)).RootElement.GetProperty("errorCode").GetString();

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());
}
