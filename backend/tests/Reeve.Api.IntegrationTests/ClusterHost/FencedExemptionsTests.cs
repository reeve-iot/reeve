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
    private const string Kept = "exempt, read index kept";
    private const string Skipped = "exempt, read index skipped";

    private static readonly string[] Expected =
    [
        $"POST api/auth/login | {Kept}",
        $"POST api/auth/change-bootstrap-password | {Kept}",
        $"GET api/auth/oidc/providers | {Kept}",
        $"GET api/auth/login-options | {Kept}",
        $"POST api/auth/oidc/challenge | {Kept}",
        $"GET api/auth/oidc/start | {Kept}",
        $"GET api/auth/oidc/callback | {Kept}",
        $"POST api/auth/oidc/native-exchange | {Kept}",
        $"POST api/auth/logout/all | {Kept}",
        $"POST api/auth/logout | {Kept}",
        $"GET api/auth/me | {Kept}",
        $"POST api/auth/2fa/verify | {Kept}",
        $"POST api/auth/2fa/reset/{{token}} | {Kept}",
        $"POST api/auth/2fa/webauthn/begin-assertion | {Kept}",
        $"POST api/auth/2fa/webauthn/verify-assertion | {Kept}",
        $"* health/live | {Skipped}",
        $"* health/ready | {Skipped}",
        $"* health/details | {Skipped}",
        $"* metrics | {Skipped}",
        $"GET version | {Skipped}",
        $"GET api/client-config | {Skipped}",
        $"GET api/system/status | {Skipped}",
        $"GET api/system/replicas/{{replicaId}}/logs | {Skipped}",
        $"GET api/admin/recovery/status | {Skipped}",
        $"GET api/admin/recovery/plugins | {Skipped}",
        $"POST api/admin/recovery/plugins/{{id:guid}}/toggle | {Skipped}",
        $"POST api/admin/recovery/restart | {Skipped}",
        $"POST api/admin/cluster/skips | {Skipped}",
        $"POST api/admin/cluster/skips/{{id:long}}/close | {Skipped}",
        $"GET api/admin/cluster/status | {Skipped}",
    ];

    [Fact]
    public async Task The_endpoints_reachable_when_fenced_and_their_read_index_choice_are_exactly_the_reviewed_table()
    {
        await factory.ResetDatabaseAsync();

        var marked = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<AllowWhenFencedAttribute>() is not null
                || endpoint.Metadata.GetMetadata<SkipReadIndexAttribute>() is not null)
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
        var exempt = endpoint.Metadata.GetMetadata<AllowWhenFencedAttribute>() is not null;
        var skipped = endpoint.Metadata.GetMetadata<SkipReadIndexAttribute>() is not null;
        var choice = (exempt, skipped) switch
        {
            (true, true) => Skipped,
            (true, false) => Kept,
            _ => "not exempt, read index skipped",
        };
        return $"{verbs} {route} | {choice}";
    }
}
