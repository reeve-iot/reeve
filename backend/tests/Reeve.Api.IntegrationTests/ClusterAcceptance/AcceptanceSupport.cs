using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Npgsql;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class AcceptanceSupport
{
    public static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);

    public static async Task<Guid> AdministratorAsync(ClusterAcceptanceFactory factory, string name)
    {
        var admin = await factory.CreateUserAsync($"{name}-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        AcceptanceIdentity.Set(admin);
        return admin;
    }

    public static async Task<(HttpResponseMessage Response, TimeSpan Elapsed)> TimedAsync(Func<Task<HttpResponseMessage>> request)
    {
        var clock = Stopwatch.StartNew();
        var response = await request();
        clock.Stop();
        return (response, clock.Elapsed);
    }

    public static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("errorCode").GetString();
    }

    public static string[] SkippedTypes(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Reeve-Skipped", out var values)
            ? [.. values.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))]
            : [];

    public static long SeqOf(HttpResponseMessage response) =>
        long.Parse(response.Headers.GetValues("Reeve-Seq").Single(), System.Globalization.CultureInfo.InvariantCulture);

    public static async Task AssertAcknowledgedAsync(
        ClusterAcceptanceFactory factory, HttpResponseMessage response, TimeSpan elapsed, bool underSkip = false)
    {
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        response.StatusCode.Should().NotBe(HttpStatusCode.Accepted, "an unconfirmed write is not an acknowledged one");
        if (!underSkip)
        {
            SkippedTypes(response).Should().BeEmpty("no skip is open");
        }

        elapsed.Should().BeLessThan(factory.AckTimeout);
    }

    public static async Task<T?> ScalarAsync<T>(ClusterAcceptanceFactory factory, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    public static Task<string?> MemberStateAsync(ClusterAcceptanceFactory factory, string replicaId) =>
        ScalarAsync<string>(factory, "SELECT state FROM reeve_cluster.member WHERE replica_id = @id", ("id", replicaId));

    public static async Task<long> ChangeLogHeadAsync(ClusterAcceptanceFactory factory) =>
        await ScalarAsync<long?>(factory, "SELECT max(seq) FROM reeve_cluster.change_log") ?? 0;

    public static async Task<long> FirstEntryAfterAsync(ClusterAcceptanceFactory factory, string aggregateType, long after) =>
        await ScalarAsync<long?>(
            factory, "SELECT min(seq) FROM reeve_cluster.change_log WHERE aggregate_type = @type AND seq > @after",
            ("type", aggregateType), ("after", after))
        ?? throw new InvalidOperationException($"No entry of {aggregateType} was appended after seq {after}.");
}
