using Microsoft.AspNetCore.Routing;

namespace Reeve.Infrastructure.Plugins.Routes;

public sealed class PluginRouteSet
{
    private PluginRouteSet(IReadOnlyList<RouteEndpoint> endpoints, PluginRouteLease? lease, string? refusal)
    {
        Endpoints = endpoints;
        Lease = lease;
        Refusal = refusal;
    }

    public static PluginRouteSet None { get; } = new([], null, null);

    public IReadOnlyList<RouteEndpoint> Endpoints { get; }

    public string? Refusal { get; }

    internal PluginRouteLease? Lease { get; }

    internal static PluginRouteSet Accepted(IReadOnlyList<RouteEndpoint> endpoints, PluginRouteLease lease) => new(endpoints, lease, null);

    internal static PluginRouteSet Refused(string reason) => new([], null, reason);
}
