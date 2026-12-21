using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.HealthChecks;

namespace Reeve.Api.Registration;

internal static class HealthRegistration
{
    private const string DegradedTag = "degraded";

    public static void AddReeveHealth(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddHealthChecks()
            .AddAsyncCheck("postgresql", async () =>
            {
                var connectionString = configuration.GetConnectionString("PrimaryDatabase");

                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    return HealthCheckResult.Unhealthy("PrimaryDatabase connection string is not configured.");
                }

                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();

                return HealthCheckResult.Healthy("PostgreSQL connection established.");
            }, tags: ["ready"])
            .AddAsyncCheck("postgresql-replica", async () =>
            {
                var replicaConnectionString = configuration.GetConnectionString("ReplicaDatabase");

                if (string.IsNullOrWhiteSpace(replicaConnectionString))
                {
                    return HealthCheckResult.Healthy("No read-replica configured; reads use the primary.");
                }

                await using var connection = new NpgsqlConnection(replicaConnectionString);
                await connection.OpenAsync();

                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_is_in_recovery();";
                var inRecovery = await command.ExecuteScalarAsync() as bool? ?? false;

                return inRecovery
                    ? HealthCheckResult.Healthy("Read-replica connection established (standby).")
                    : HealthCheckResult.Degraded("Configured read-replica endpoint is NOT a standby (pg_is_in_recovery=false).");
            }, tags: [DegradedTag])
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck<ResilientRedisHealthCheck>("redis", tags: [DegradedTag])
            .AddCheck<DiscoveryHealthCheck>("discovery", tags: [DegradedTag])
            .AddCheck<ObservationReplicationHealthCheck>("observation-replication", tags: [DegradedTag])
            .AddCheck<Reeve.Infrastructure.BackendCluster.BackendSiloHealthCheck>("backend-silo", tags: [DegradedTag])
            .AddSafeModeReadiness()
            .AddReeveClusterReadiness(ReadinessResponse.ClusterCheck, ["ready"]);
    }

    public static void MapReeveHealth(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("live")
        }).AllowWhenFenced().SkipReadIndex();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
            ResponseWriter = ReadinessResponse.WriteAsync
        }).AllowWhenFenced().SkipReadIndex();

        app.MapHealthChecks("/health/details", new HealthCheckOptions
        {
            ResponseWriter = async (context, report) =>
            {
                ReadinessResponse.MarkDetails(context, report);
                var safeModeStateForHealth = context.RequestServices.GetRequiredService<ISafeModeState>();
                var secretDiagnostics = context.RequestServices.GetRequiredService<Reeve.Infrastructure.Secrets.SecretDiagnosticsSnapshot>();
                context.Response.ContentType = "application/json";
                var response = HealthDetailsResponse.ForCaller(
                    report,
                    await HealthDetailsAccess.MayViewDetailAsync(context),
                    safeModeStateForHealth.IsActive,
                    safeModeStateForHealth.Reason,
                    secretDiagnostics.UnresolvedReferenceCount,
                    secretDiagnostics.UnresolvedReferencesAsOf);
                await context.Response.WriteAsJsonAsync(response, response.GetType());
            }
        }).AllowWhenFenced().SkipReadIndex();
    }
}
