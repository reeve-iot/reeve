using System.Text.RegularExpressions;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed partial class ClusterStartupTests : IAsyncLifetime
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);

    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task The_skip_command_opens_and_closes_a_skip_without_joining_the_cluster()
    {
        await ChildHostEnvironment.MigrateAsync(fixture, ProcessTimeout);

        using var open = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
            "--cluster-skip", "open", "--type", "egress", "--from", "1000000", "--reason", "integration test", "--by", "operator");
        (await open.WaitForExitAsync(ProcessTimeout)).Should().Be(0, open.Log);
        var opened = OpenedSkip().Match(open.Log);
        opened.Success.Should().BeTrue(open.Log);
        var id = opened.Groups[1].Value;

        foreach (var attempt in new[] { 1, 2 })
        {
            using var close = Start(
                ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
                "--cluster-skip", "close", "--id", id, "--by", "operator");
            (await close.WaitForExitAsync(ProcessTimeout)).Should().Be(0, $"close attempt {attempt}\n{close.Log}");
        }

        using var unknown = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
            "--cluster-skip", "close", "--id", "999999999", "--by", "operator");
        (await unknown.WaitForExitAsync(ProcessTimeout)).Should().Be(1, unknown.Log);

        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var members = new NpgsqlCommand("SELECT count(*) FROM reeve_cluster.member WHERE replica_id = 'reeve-skip-cli'", connection);
        ((long)(await members.ExecuteScalarAsync())!).Should().Be(0, "the command exits before it could join");
    }

    [Fact]
    public async Task A_missing_replica_id_refuses_the_host_before_it_is_built()
    {
        using var host = Start(ServingEnvironment(replicaId: null, "00:00:30", out _));

        var exitCode = await host.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().NotBe(0, host.Log);
        host.Log.Should().Contain("REPLICA_ID");
    }

    private Dictionary<string, string> ServingEnvironment(string? replicaId, string leaseTtl, out int port) =>
        ChildHostEnvironment.Serving(fixture, replicaId, leaseTtl, out port);

    private static ChildHost Start(Dictionary<string, string> environment, params string[] arguments) =>
        ChildHost.Start(environment, arguments);

    [GeneratedRegex(@"Opened (\d+)")]
    private static partial Regex OpenedSkip();
}
