using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Telemetry;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class MetricsApiTests
{
    private readonly ReeveApiFactory factory;

    public MetricsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task Get_metrics_returns_ok_when_no_bearer_token_configured()
    {
        var client = factory.CreateClient();
        var response = await client.GetAsync("/metrics");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task Get_metrics_returns_prometheus_text_format()
    {
        var client = factory.CreateClient();
        var response = await client.GetAsync("/metrics");

        response.EnsureSuccessStatusCode();
        var contentType = response.Content.Headers.ContentType?.MediaType;
        contentType.Should().Contain("text/plain");
    }

    [Fact]
    public async Task Get_metrics_exposes_all_domain_metrics()
    {
        var client = factory.CreateClient();
        var response = await client.GetAsync("/metrics");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotBeEmpty();
        body.Should().Contain("# TYPE");
        body.Should().Contain("# HELP");
    }

    [Fact]
    public async Task Get_metrics_exposes_the_always_observed_workload_gauge()
    {
        await using var scrapeTarget = factory.WithWebHostBuilder(_ => { });
        var response = await scrapeTarget.CreateClient().GetAsync("/metrics");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain(
            WorkloadMetrics.InstancesByStateGauge,
            "an ObservableGauge is collected on every scrape, so its absence means the exporter serialised nothing "
            + "even though it answered 200 — the failure mode that let a broken /metrics look healthy to a scraper");
    }

    [Fact]
    public async Task Get_metrics_with_bearer_token_returns_ok_when_token_matches()
    {
        await using var factoryWithToken = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Metrics:BearerToken", "test-secret-token");
        });
        var clientWithAuth = factoryWithToken.CreateClient();
        clientWithAuth.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-secret-token");

        var response = await clientWithAuth.GetAsync("/metrics");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task Get_metrics_with_bearer_token_returns_401_when_token_missing()
    {
        await using var factoryWithToken = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Metrics:BearerToken", "test-secret-token");
        });
        var clientNoAuth = factoryWithToken.CreateClient();

        var response = await clientNoAuth.GetAsync("/metrics");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Get_metrics_with_bearer_token_returns_401_when_token_wrong()
    {
        await using var factoryWithToken = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Metrics:BearerToken", "correct-token");
        });
        var clientWrongToken = factoryWithToken.CreateClient();
        clientWrongToken.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");

        var response = await clientWrongToken.GetAsync("/metrics");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }
}
