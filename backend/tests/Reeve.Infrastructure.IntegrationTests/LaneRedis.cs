namespace Reeve.Infrastructure.IntegrationTests;

internal static class LaneRedis
{
    public static string? CiHost => Environment.GetEnvironmentVariable("CI_REDIS_HOST");

    public static string CompositionConnectionString =>
        $"{CiHost ?? "localhost"}:6379,abortConnect=false,connectTimeout=100";
}
