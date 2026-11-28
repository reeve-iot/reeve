namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class WorkloadGatewayRoute
{
    public const string PathPrefix = "/ws/workloads/";

    public static string? Compose(string? baseUrl, Guid instanceId)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        var trimmed = baseUrl.Trim().TrimEnd('/');
        var endpointSegment = PathPrefix.TrimEnd('/');
        return trimmed.EndsWith(endpointSegment, StringComparison.OrdinalIgnoreCase)
            ? $"{trimmed}/{instanceId:D}"
            : $"{trimmed}{PathPrefix}{instanceId:D}";
    }
}
