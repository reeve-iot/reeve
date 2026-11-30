using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ClusterHostTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_single_host_joins_serves_and_answers_writes()
    {
        await factory.ResetDatabaseAsync();
        await factory.Services.WaitUntilServingAsync();
        var defaultUserId = TestAuthHandler.UserId;
        try
        {
            var report = await factory.Services.GetRequiredService<HealthCheckService>()
                .CheckHealthAsync(registration => registration.Name == ClusterReadiness.CheckName);
            report.Entries[ClusterReadiness.CheckName].Data["phase"].Should().Be("Serving");

            using var client = factory.CreateClient();
            (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);

            var adminUserId = await factory.CreateUserAsync("cluster-admin", SeedIds.AdministratorRoleId);
            var memberUserId = await factory.CreateUserAsync("cluster-member", SeedIds.HouseholdMemberRoleId);
            TestAuthHandler.UserId = memberUserId;
            var write = await client.PostAsJsonAsync("/api/locations/me", new UpdateUserLocationRequest(
                52.2297, 21.0122, null, null, null, null, factory.Clock.UtcNow.AddHours(-1), DeviceKind.Phone, null));
            write.EnsureSuccessStatusCode();

            TestAuthHandler.UserId = adminUserId;
            var history = await client.GetFromJsonAsync<IReadOnlyCollection<UserLocationResponse>>(
                $"/api/locations/user/{memberUserId}/history?limit=100");
            history.Should().ContainSingle();
        }
        finally
        {
            TestAuthHandler.UserId = defaultUserId;
            factory.Clock.Reset();
        }
    }

    [Fact]
    public async Task A_stopped_host_drains_and_its_id_serves_again()
    {
        var replicaId = $"drain-{Guid.NewGuid():N}";
        string connectionString;
        await using (var first = Replica(replicaId))
        {
            using var client = first.CreateClient();
            await first.Services.WaitUntilServingAsync();
            connectionString = first.Services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase")!;
            (await MemberStateAsync(connectionString, replicaId)).Should().Be("active");
        }

        (await MemberStateAsync(connectionString, replicaId)).Should().Be("draining");

        await using var second = Replica(replicaId);
        using var secondClient = second.CreateClient();
        await second.Services.WaitUntilServingAsync();
        (await MemberStateAsync(connectionString, replicaId)).Should().Be("active");
    }

    private WebApplicationFactory<Program> Replica(string replicaId) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Workflow:Engine:ReplicaId", replicaId));

    private static async Task<string?> MemberStateAsync(string connectionString, string replicaId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT state FROM reeve_cluster.member WHERE replica_id = @id", connection);
        command.Parameters.AddWithValue("id", replicaId);
        return await command.ExecuteScalarAsync() as string;
    }
}
