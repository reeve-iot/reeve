using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class LaneWritesFromARequestTests : IAsyncLifetime
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly SavingOnStopFactory probe;

    public LaneWritesFromARequestTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        probe = new SavingOnStopFactory(factory.Services);
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"lane-writes-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        factory.Services.GetRequiredService<PluginRegistry>()
            .TryRegister(probe, PluginFactoryOrigin.HotNativeInstall, "1.0.0").Should().BeTrue();
    }

    public ValueTask DisposeAsync()
    {
        factory.Services.GetRequiredService<PluginRegistry>().Unregister(probe.PluginTypeId);
        TestAuthHandler.UserId = defaultUserId;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_disable_request_stops_the_plugin_whose_captured_stop_write_commits_with_its_entry()
    {
        var instanceId = await RunningInstanceAsync();
        var before = await MaxSeqAsync();

        var response = await client.PutAsJsonAsync(
            $"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await ShouldHaveSavedOutsideEveryScopeAsync(before);
    }

    [Fact]
    public async Task A_reload_request_stops_the_plugin_whose_captured_stop_write_commits_with_its_entry()
    {
        var instanceId = await RunningInstanceAsync();
        var before = await MaxSeqAsync();

        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await ShouldHaveSavedOutsideEveryScopeAsync(before);
    }

    private async Task<Guid> RunningInstanceAsync()
    {
        var instanceId = await factory.CreatePluginInstanceAsync(probe.PluginTypeId, "Lane write probe", isEnabled: true);
        var manager = factory.Services.GetRequiredService<PluginInstanceManager>();
        await Waits.UntilAsync(() => manager.IsInstanceRunning(instanceId), "convergence starts the enabled instance");
        await manager.SettledAsync(instanceId);
        return instanceId;
    }

    private async Task ShouldHaveSavedOutsideEveryScopeAsync(long before)
    {
        var (workflowId, scopeAmbient, failure) = await probe.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        scopeAmbient.Should().BeFalse("the lane runs in no caller's cluster scope");
        failure.Should().BeNull("a captured save outside every scope is accepted");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.WorkflowEnabledStates.FindAsync(workflowId)).Should().NotBeNull();
        (await EntriesForAsync(workflowId, before)).Should().Be(1, "the save was captured, not written around the change log");
    }

    private async Task<long> MaxSeqAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand("SELECT coalesce(max(seq), 0) FROM reeve_cluster.change_log", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> EntriesForAsync(Guid workflowId, long after)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM reeve_cluster.change_log WHERE seq > @seq AND aggregate_type = 'workflow' AND aggregate_key = @key",
            connection);
        command.Parameters.AddWithValue("seq", after);
        command.Parameters.AddWithValue("key", workflowId.ToString());
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private sealed class SavingOnStopFactory(IServiceProvider services) : IPluginFactory
    {
        public TaskCompletionSource<(Guid WorkflowId, bool ScopeAmbient, Exception? Failure)> Stopped { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private IServiceProvider Services { get; } = services;

        public string PluginTypeId { get; } = $"lane-write-probe-{Guid.NewGuid():N}";
        public string DisplayName => "Lane write probe";
        public string Description => "Saves a captured row from its stop.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Plugin(this);

        private sealed class Plugin(SavingOnStopFactory owner) : IReevePlugin
        {
            public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public async Task StopAsync(CancellationToken cancellationToken)
            {
                var workflowId = Guid.NewGuid();
                var ambient = owner.Services.GetRequiredService<IClusterScopeAccessor>().Current is not null;
                try
                {
                    await using var scope = owner.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                    db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, true));
                    await db.SaveChangesAsync(cancellationToken);
                    owner.Stopped.TrySetResult((workflowId, ambient, null));
                }
                catch (Exception ex)
                {
                    owner.Stopped.TrySetResult((workflowId, ambient, ex));
                }
            }

            public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, "ok", DateTimeOffset.UtcNow);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
