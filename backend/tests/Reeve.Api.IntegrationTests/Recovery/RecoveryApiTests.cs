using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Recovery;

[Collection("IntegrationTests")]
public sealed class RecoveryApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public RecoveryApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task GetStatus_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetPlugins_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("/api/admin/recovery/plugins");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostRestart_returns_401_when_unauthenticated()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.PostAsync("/api/admin/recovery/restart", null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetStatus_returns_403_for_user_without_home_manage()
    {
        var memberId = await factory.CreateUserAsync("recovery-member-status", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var response = await client.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetStatus_returns_200_with_safeMode_false_when_not_in_safe_mode()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-status", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<RecoveryStatusResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        status.Should().NotBeNull();
        status!.SafeMode.Should().BeFalse();
    }

    [Fact]
    public async Task GetStatus_returns_200_with_consecutive_failures_from_db()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-status-cf", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.BootStates.SingleOrDefaultAsync();
            row.Should().NotBeNull("the factory reset gives every test the singleton boot state row to arrange on");
            row!.ConsecutiveFailures = 1;
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<RecoveryStatusResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        status!.ConsecutiveFailures.Should().Be(1);
    }

    [Fact]
    public async Task TogglePlugin_disables_enabled_plugin_in_db()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-toggle", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "My Example Plugin", isEnabled: true);

        var response = await client.PostAsync($"/api/admin/recovery/plugins/{instanceId}/toggle", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<RecoveryPluginToggleResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        body!.IsEnabled.Should().BeFalse("toggle of an enabled plugin disables it");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var plugin = await db.PluginInstances.FindAsync(instanceId);
        plugin!.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task TogglePlugin_re_enables_disabled_plugin_in_db()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-reenable", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "My Plugin Disabled", isEnabled: false);

        var response = await client.PostAsync($"/api/admin/recovery/plugins/{instanceId}/toggle", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<RecoveryPluginToggleResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        body!.IsEnabled.Should().BeTrue("toggle of a disabled plugin enables it");
    }

    [Fact]
    public async Task TogglePlugin_returns_404_for_unknown_plugin_id()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-toggle-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsync($"/api/admin/recovery/plugins/{Guid.NewGuid()}/toggle", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetPlugins_returns_list_of_plugin_instances()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-plugins-list", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Listed Plugin", isEnabled: true);

        var response = await client.GetAsync("/api/admin/recovery/plugins");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var plugins = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<RecoveryPluginRow>>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        plugins.Should().NotBeNull();
        plugins!.Should().Contain(p => p.Id == instanceId);
    }

    [Fact]
    public async Task GetStatus_attributes_the_per_process_safe_mode_facts_to_a_named_replica()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-status-attr", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<RecoveryStatusResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        status!.ReplicaId.Should().NotBeNullOrWhiteSpace(
            "safeMode/reason are PER-PROCESS facts and must never be reported without naming the replica they describe");
        status.Replicas.Should().Contain(r => r.IsCurrent && r.ReplicaId == status.ReplicaId,
            "the fleet view must always include the replica that answered");
    }

    [Fact]
    public async Task PostRestart_returns_404_for_an_unknown_replica_and_stops_nothing()
    {
        var adminId = await factory.CreateUserAsync("recovery-admin-restart-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/admin/recovery/restart",
            new { confirm = true, replicaId = "no-such-replica-9f2c" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be(RecoveryErrorCodes.ReplicaNotRunning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PostRestart_without_a_replica_id_above_one_replica_returns_400_and_stops_nothing(string? replicaId)
    {
        var terminator = Substitute.For<IRecoveryHostTerminator>();
        var running = Substitute.For<IRunningReplicas>();
        running.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(
            new HashSet<string> { "recovery-self", "recovery-peer" }));

        using var multiFactory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<RecoveryRestartCoordinator>();
            services.AddSingleton(sp => new RecoveryRestartCoordinator(
                sp.GetRequiredService<IRecoveryReplicaIdentity>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
                sp.GetRequiredService<IReplicaBootStateStore>(),
                running,
                sp.GetRequiredService<IReplicaRequestRelay>(),
                terminator,
                Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
                NullLogger<RecoveryRestartCoordinator>.Instance));
        }));
        var multiClient = multiFactory.CreateClient();

        var adminId = await factory.CreateUserAsync("recovery-admin-restart-400", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await multiClient.PostAsJsonAsync("/api/admin/recovery/restart", new { confirm = true, replicaId });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be(RecoveryErrorCodes.RestartTargetRequired,
            "a script must be able to tell \"name a replica\" from \"send confirm\"");
        terminator.DidNotReceive().ScheduleStop(Arg.Any<string>());
    }

    private async Task SeedBootRowAsync(string replicaId, int consecutiveFailures)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            """INSERT INTO bootstrap.replica_boot_state ("ReplicaId", "ConsecutiveFailures") VALUES ({0}, {1})""",
            replicaId, consecutiveFailures);
    }

    private async Task<ReplicaBootStateRow?> BootRowAsync(string replicaId) =>
        (await factory.Services.GetRequiredService<IReplicaBootStateStore>().ReadAllAsync())
            .SingleOrDefault(r => r.ReplicaId == replicaId);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task PostRestart_returns_202_and_resets_consecutive_failures()
    {
        using var isolatedFactory = factory.WithWebHostBuilder(_ => { });
        var isolatedClient = isolatedFactory.CreateClient();

        var adminId = await factory.CreateUserAsync("recovery-admin-restart", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.BootStates.SingleOrDefaultAsync();
            row.Should().NotBeNull("the factory reset gives every test the singleton boot state row to arrange on");
            row!.ConsecutiveFailures = 1;
            await db.SaveChangesAsync();
        }

        var selfId = isolatedFactory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;
        var response = await isolatedClient.PostAsJsonAsync("/api/admin/recovery/restart", new { confirm = true, replicaId = selfId });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.BootStates.SingleOrDefaultAsync();
            row.Should().NotBeNull();
            row!.ConsecutiveFailures.Should().Be(0, "restart endpoint resets the failure counter before signalling shutdown");
        }
    }

    [Fact]
    public async Task GetStatus_reports_a_peers_safe_mode_from_its_status_report_and_unknown_without_one()
    {
        var peerId = $"recovery-peer-{Guid.NewGuid():N}";
        var silentId = $"recovery-silent-{Guid.NewGuid():N}";
        await SeedBootRowAsync(peerId, consecutiveFailures: 0);
        await SeedBootRowAsync(silentId, consecutiveFailures: 0);
        using var peerFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", "recovery-status-host");
            builder.ConfigureServices(services =>
            {
                var original = services.Last(d => d.ServiceType == typeof(Reeve.Cluster.IClusterStatus));
                services.Remove(original);
                services.AddSingleton<Reeve.Cluster.IClusterStatus>(sp => new PeerInjectingClusterStatus(
                    (Reeve.Cluster.IClusterStatus)(original.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)), peerId));
            });
        });
        var peerClient = peerFactory.CreateClient();
        var adminId = await factory.CreateUserAsync("recovery-admin-status-peer", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var status = await peerClient.GetFromJsonAsync<RecoveryStatusResponse>("/api/admin/recovery/status",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        status!.Replicas.Should().ContainSingle(r => r.ReplicaId == peerId).Which.SafeMode.Should().BeTrue();
        status.Replicas.Should().ContainSingle(r => r.ReplicaId == silentId).Which.SafeMode.Should().BeNull();
    }

    [Fact]
    public async Task GetStatus_reports_safeMode_true_when_ISafeModeState_IsActive_is_true()
    {
        using var safeModeFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ISafeModeState));
                services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Test-induced safe mode."));
            });
        });
        var safeModeClient = safeModeFactory.CreateClient();

        var adminId = await factory.CreateUserAsync("recovery-safe-status", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await safeModeClient.GetAsync("/api/admin/recovery/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<RecoveryStatusResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        status!.SafeMode.Should().BeTrue();
        status.Reason.Should().Be("Test-induced safe mode.");
    }

    [Fact]
    public async Task OidcChallenge_returns_503_in_safe_mode()
    {
        using var safeModeFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ISafeModeState));
                services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Test safe mode"));
            });
        });
        var safeModeClient = safeModeFactory.CreateClient();

        var response = await safeModeClient.PostAsJsonAsync("/api/auth/oidc/challenge",
            new { providerId = Guid.NewGuid() });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable,
            "OIDC challenge must be blocked in safe mode");
    }

    [Fact]
    public async Task OidcProviders_returns_empty_array_in_safe_mode()
    {
        using var safeModeFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ISafeModeState));
                services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Test safe mode"));
            });
        });
        var safeModeClient = safeModeFactory.CreateClient();

        var response = await safeModeClient.GetAsync("/api/auth/oidc/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var providers = await response.Content.ReadFromJsonAsync<IReadOnlyList<object>>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        providers.Should().BeEmpty("OIDC provider list must be empty in safe mode");
    }

    [Fact]
    public async Task OidcCallback_returns_503_in_safe_mode()
    {
        using var safeModeFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ISafeModeState));
                services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Test safe mode"));
            });
        });
        var safeModeClient = safeModeFactory.CreateClient();

        var response = await safeModeClient.GetAsync(
            "/api/auth/oidc/callback?code=test-code&state=test-state");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable,
            "OIDC callback must be blocked in safe mode");
    }

    [Fact]
    public async Task BootState_table_contains_exactly_one_row_after_reset()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var count = await db.BootStates.CountAsync();
        count.Should().Be(1, "bootstrap.boot_state must contain exactly one singleton row");
    }

    [Fact]
    public void The_default_host_gets_the_Redis_watcher_registry_and_its_refresher()
    {
        var registry = factory.Services.GetRequiredService<Reeve.Api.Services.IWorkflowWatcherRegistry>();
        var refreshers = factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<Reeve.Api.Services.WorkflowWatcherLeaseService>();

        registry.Should().BeOfType<Reeve.Api.Services.RedisWorkflowWatcherRegistry>();
        refreshers.Should().ContainSingle("a Redis registry without a refresher lets every watch expire after two minutes");
    }

    private sealed class PeerInjectingClusterStatus(Reeve.Cluster.IClusterStatus inner, string peerId) : Reeve.Cluster.IClusterStatus
    {
        public async Task<Reeve.Cluster.ClusterStatusRead> ReadAsync(CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(cancellationToken);
            var values = new Reeve.Infrastructure.Cluster.ReplicaStatus.ReeveStatusValues
            {
                ProcessId = Guid.NewGuid(),
                ProcessStartedAtUtc = read.ReadAt,
                SafeMode = true,
                SafeModeReason = "Test-induced safe mode.",
                PluginFaultsKnown = true,
                FaultedPlugins = [],
                PluginsWaitingForSecret = [],
                SecretProvidersKnown = true,
                SecretProviders = [],
                UnresolvedSecretReferences = 0,
                HeldUnitKinds = [],
            };
            var peer = new Reeve.Cluster.ClusterMemberStatus
            {
                ReplicaId = peerId,
                Epoch = 1,
                State = "active",
                LeaseExpiresAt = read.ReadAt.AddSeconds(20),
                LeaseValid = true,
                AppliedSeq = 0,
                ServingSince = read.ReadAt,
                Version = "1.0.0",
                Protocol = 1,
                Sections =
                [
                    new Reeve.Cluster.ClusterStatusSection
                    {
                        Name = "reeve",
                        Age = TimeSpan.Zero,
                        Values = JsonSerializer.SerializeToElement(values.ToSectionValues()),
                    },
                ],
                Fences = [],
            };
            return read with { Members = [.. read.Members, peer] };
        }
    }
}
