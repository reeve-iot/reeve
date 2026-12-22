using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class FencedExemptionsTests(ReeveApiFactory factory)
{
    private static readonly string[] Expected =
    [
        "POST api/auth/login",
        "POST api/auth/change-bootstrap-password",
        "GET api/auth/oidc/providers",
        "GET api/auth/login-options",
        "POST api/auth/oidc/challenge",
        "GET api/auth/oidc/start",
        "GET api/auth/oidc/callback",
        "POST api/auth/oidc/native-exchange",
        "POST api/auth/logout/all",
        "POST api/auth/logout",
        "GET api/auth/me",
        "POST api/auth/2fa/verify",
        "POST api/auth/2fa/reset/{token}",
        "POST api/auth/2fa/webauthn/begin-assertion",
        "POST api/auth/2fa/webauthn/verify-assertion",
        "* health/live",
        "* health/ready",
        "* health/details",
        "* metrics",
        "GET version",
        "GET api/client-config",
        "GET api/system/status",
        "GET api/system/replicas/{replicaId}/logs",
        "GET api/admin/recovery/status",
        "GET api/admin/recovery/plugins",
        "POST api/admin/recovery/plugins/{id:guid}/toggle",
        "POST api/admin/recovery/restart",
        "GET api/admin/cluster/status",
    ];

    [Fact]
    public async Task The_endpoints_reachable_in_safe_mode_are_exactly_the_reviewed_table()
    {
        await factory.ResetDatabaseAsync();

        var marked = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<AllowWhenFencedAttribute>() is not null)
            .Select(Describe)
            .Distinct()
            .ToList();

        marked.Should().NotBeEmpty("the host's endpoint table is composed once it has started");
        marked.AddRange(MarkedHubMembers());
        marked.Should().BeEquivalentTo(Expected);
    }

    private static IEnumerable<string> MarkedHubMembers() =>
        typeof(Program).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(Hub)) && !type.IsAbstract)
            .SelectMany(hub => hub.IsDefined(typeof(AllowWhenFencedAttribute), inherit: true)
                ? [$"hub {hub.Name} | exempt"]
                : hub.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(method => method.IsDefined(typeof(AllowWhenFencedAttribute), inherit: true))
                    .Select(method => $"hub {hub.Name}.{method.Name} | exempt"));

    private static string Describe(RouteEndpoint endpoint)
    {
        var route = (endpoint.RoutePattern.RawText ?? string.Empty).Trim('/');
        var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
        var verbs = methods is { Count: > 0 } && route != "metrics" ? string.Join('|', methods.Order(StringComparer.Ordinal)) : "*";
        return $"{verbs} {route}";
    }
}
