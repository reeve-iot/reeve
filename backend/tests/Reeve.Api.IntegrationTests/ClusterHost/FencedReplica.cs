using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterHost;

internal sealed class FencedReplica : IAsyncDisposable
{
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    private readonly WebApplicationFactory<Program> host;
    private readonly string replicaId;

    private FencedReplica(WebApplicationFactory<Program> host, string replicaId)
    {
        this.host = host;
        this.replicaId = replicaId;
        Client = host.CreateClient();
    }

    public HttpClient Client { get; }

    public HttpClient CreateUnboundedClient()
    {
        var client = host.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    public string ReplicaId => replicaId;

    public IServiceProvider Services => host.Services;

    public TestServer Server => host.Server;

    public static async Task<FencedReplica> StartServingAsync(
        ReeveApiFactory factory, Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string>? settings = null, string name = "fence", string? replicaId = null)
    {
        replicaId ??= $"{name}-{Guid.NewGuid():N}";
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workflow:Engine:ReplicaId", replicaId);
            builder.UseSetting("Cluster:RejoinBackoff", "00:30:00");
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }

            if (configureServices is not null)
            {
                builder.ConfigureServices(configureServices);
            }
        });
        var replica = new FencedReplica(host, replicaId);
        await host.Services.WaitUntilServingAsync();
        return replica;
    }

    public async Task FenceAsync()
    {
        await EndMembershipAsync(host.Services);
        var health = host.Services.GetRequiredService<HealthCheckService>();
        using var bound = new CancellationTokenSource(Wait);
        string? phase;
        while ((phase = await PhaseAsync(health, bound.Token)) != nameof(ReplicaPhase.Fenced))
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), bound.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The replica did not fence: it is {phase}.");
            }
        }
    }

    public static async Task EndMembershipAsync(IServiceProvider services)
    {
        await using var connection = new NpgsqlConnection(
            services.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE reeve_cluster.member SET state = 'fenced', lease_expires_at = now() WHERE replica_id = @id", connection);
        command.Parameters.AddWithValue("id", services.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!);
        (await command.ExecuteNonQueryAsync()).Should().Be(1, "the replica holds exactly one member row");
    }

    private static async Task<string?> PhaseAsync(HealthCheckService health, CancellationToken cancellationToken)
    {
        var report = await health.CheckHealthAsync(registration => registration.Name == ClusterReadiness.CheckName, cancellationToken);
        return report.Entries[ClusterReadiness.CheckName].Data["phase"] as string;
    }

    public Task DrainAsync(CancellationToken cancellationToken) => host.Services.GetServices<IHostedService>()
        .OfType<IHostedLifecycleService>().Single(service => service.GetType().Name == "MembershipDriver").StoppingAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await host.DisposeAsync();
    }
}
