using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class ConcurrencyLimiterExemptionsTests(ReeveApiFactory factory)
{
    private static readonly string[] ExpectedOutsideHubs =
    [
        "* ws/workloads/{instanceId}",
        "* ws/pools/{poolId}",
        "GET media/matter-bridge/stream",
        "GET api/devices/{id:guid}/camera/webrtc.ws",
        "GET api/devices/{id:guid}/camera/events/{eventId}/clip.mp4",
        "GET api/devices/{id:guid}/camera/stream.mp4",
        "GET api/devices/{id:guid}/camera/stream.ws",
    ];

    private static readonly string[] PoolSiloLivenessRoutes =
    [
        "POST api/pool-cluster/membership/initialize",
        "POST api/pool-cluster/membership/cleanup",
        "POST api/pool-cluster/membership/read-row",
        "POST api/pool-cluster/membership/read-all",
        "POST api/pool-cluster/membership/insert",
        "POST api/pool-cluster/membership/update",
        "POST api/pool-cluster/membership/i-am-alive",
        "POST api/pool-cluster/storage/read",
        "POST api/pool-cluster/storage/write",
        "POST api/pool-cluster/storage/clear",
        "POST api/pool-cluster/certificate",
    ];

    [Fact]
    public async Task Every_hub_and_exactly_the_reviewed_long_lived_routes_are_exempt_from_the_concurrency_limiter()
    {
        await factory.ResetDatabaseAsync();

        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .ToList();
        var hubs = endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<HubMetadata>() is not null).ToList();

        hubs.Select(endpoint => endpoint.Metadata.GetMetadata<HubMetadata>()!.HubType).Distinct().Should().HaveCountGreaterThanOrEqualTo(5);
        hubs.Where(endpoint => !IsExempt(endpoint)).Select(Describe).Should().BeEmpty(
            "a hub connection would hold a global concurrency permit for as long as it stays open");
        endpoints.Where(endpoint => IsExempt(endpoint) && endpoint.Metadata.GetMetadata<HubMetadata>() is null)
            .Select(Describe)
            .Distinct()
            .Should().BeEquivalentTo([.. ExpectedOutsideHubs, .. PoolSiloLivenessRoutes]);
    }

    private static bool IsExempt(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<DisableRateLimitingAttribute>() is not null;

    private static string Describe(RouteEndpoint endpoint)
    {
        var route = (endpoint.RoutePattern.RawText ?? string.Empty).Trim('/');
        var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
        var verbs = methods is { Count: > 0 } ? string.Join('|', methods.Order(StringComparer.Ordinal)) : "*";
        return $"{verbs} {route}";
    }
}
