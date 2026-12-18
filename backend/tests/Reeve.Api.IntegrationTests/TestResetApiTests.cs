using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Providers.Kubernetes;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class TestResetApiTests
{
    private readonly ReeveApiFactory factory;

    public TestResetApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Reset_restores_administrator_permissions_and_bootstrap_admin()
    {
        await CorruptAdministratorRolePermissionsAsync();

        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        var resetResponse = await client.PostAsync("/api/test/reset", null);

        resetResponse.EnsureSuccessStatusCode();
        await AssertAdministratorHasEveryPermissionAsync();

        var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin", "TestPassword123!"));
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        login.Should().NotBeNull();
        login!.RequiresPasswordChange.Should().BeTrue();
    }

    [Fact]
    public async Task Reset_stops_stale_virtual_devices_plugin_and_allows_resync_with_new_instance()
    {
        factory.VirtualDevicesHttpResponder = HandleVirtualDevicesRequest;
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        var firstAdminId = await factory.CreateUserAsync("reset-virtual-admin-before", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = firstAdminId;

        var plugins = e2eFactory.Services.GetRequiredService<IPluginInstanceManager>();

        var firstInstanceId = await CreateVirtualDevicesPluginAsync(client, "E2E Virtual Devices Before Reset");
        await WaitUntilRunningAsync(plugins, firstInstanceId);
        await TriggerResyncAsync(client, firstInstanceId);

        plugins.IsInstanceRunning(firstInstanceId).Should().BeTrue("the reset must have a RUNNING plugin to stop");
        plugins.GetHealth(firstInstanceId).Status.Should().Be(PluginHealthStatus.Healthy);

        var resetResponse = await client.PostAsync("/api/test/reset", null);

        resetResponse.EnsureSuccessStatusCode();
        plugins.GetHealth(firstInstanceId).Status.Should().Be(PluginHealthStatus.Unknown);
        plugins.IsInstanceRunning(firstInstanceId).Should().BeFalse("reset calls StopAllAsync, so no pre-reset plugin may still be loaded");

        var secondAdminId = await factory.CreateUserAsync("reset-virtual-admin-after", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = secondAdminId;

        var secondInstanceId = await CreateVirtualDevicesPluginAsync(client, "E2E Virtual Devices After Reset");
        await WaitUntilRunningAsync(plugins, secondInstanceId);
        await TriggerResyncAsync(client, secondInstanceId);
        plugins.IsInstanceRunning(secondInstanceId).Should().BeTrue("a post-reset instance must still be able to start and resync");

        using (var scope = e2eFactory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var virtualDevicesInstances = await dbContext.PluginInstances
                .Where(instance => instance.PluginTypeId == "virtual-devices")
                .Select(instance => instance.Id)
                .ToListAsync();

            virtualDevicesInstances.Should().BeEquivalentTo(
                new[] { firstInstanceId, secondInstanceId },
                "a default-scope reset preserves plugin instance ROWS (substrate) while stopping the plugins");

            (await dbContext.PluginInstances
                    .Where(instance => instance.Id == firstInstanceId && instance.IsEnabled)
                    .AnyAsync())
                .Should().BeFalse("a preserved row stays disabled, or the recovery sweep restarts the plugin under the next reset");
        }

        var wipeResponse = await client.PostAsync("/api/test/reset?scope=all", null);
        wipeResponse.EnsureSuccessStatusCode();

        using (var scope = e2eFactory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var afterWipe = await dbContext.PluginInstances
                .Where(instance => instance.PluginTypeId == "virtual-devices")
                .Select(instance => instance.Id)
                .ToListAsync();

            afterWipe.Should().BeEmpty("scope=all truncates the integration substrate, instance rows included");
        }

    }

    [Fact]
    public async Task A_factory_reset_after_an_e2e_reset_still_gives_the_test_its_boot_state_row()
    {
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var e2eClient = e2eFactory.CreateClient();
        (await e2eClient.PostAsync("/api/test/reset", null)).EnsureSuccessStatusCode();

        await factory.ResetDatabaseAsync();

        var adminId = await factory.CreateUserAsync("reset-boot-state-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var rows = await db.BootStates.ToListAsync();
            rows.Should().ContainSingle("a factory reset hands every test the singleton row, whatever ran before");
            rows[0].ConsecutiveFailures = 1;
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/admin/recovery/status");

        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<RecoveryStatusResponse>(
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        status!.ConsecutiveFailures.Should().Be(1);
    }

    [Fact]
    public async Task An_assignment_does_not_outlive_a_reset()
    {
        var typeId = $"reset.assigned.{Guid.NewGuid():N}";
        var poolId = $"reset-pool-{Guid.NewGuid():N}"[..24];
        await SeedPoolAssignmentAsync(factory.Services, typeId, poolId);
        await factory.AwaitAppliedAsync();
        var assignments = factory.Services.GetRequiredService<IPoolAssignments>();
        assignments.PoolOf(typeId).Should().Be(poolId, "the assignment reaches the running generation before the reset");

        await factory.ResetDatabaseAsync();

        assignments.PoolOf(typeId).Should().BeNull("a reset truncates the row, and a type with no row is unplaced");
    }

    [Fact]
    public async Task The_test_endpoint_reset_keeps_the_placement_of_a_type()
    {
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();
        var typeId = $"reset.assigned.{Guid.NewGuid():N}";
        var poolId = $"reset-pool-{Guid.NewGuid():N}"[..24];
        await SeedPoolAssignmentAsync(e2eFactory.Services, typeId, poolId);
        await factory.AwaitAppliedAsync(e2eFactory.Services);
        var assignments = e2eFactory.Services.GetRequiredService<IPoolAssignments>();
        assignments.PoolOf(typeId).Should().Be(poolId, "the assignment reaches the running generation before the reset");

        (await client.PostAsync("/api/test/reset", null)).EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync(e2eFactory.Services);

        assignments.PoolOf(typeId).Should().Be(poolId, "the reset keeps the pools and the placement of the stack it runs");
    }

    [Fact]
    public async Task The_test_endpoint_reset_of_every_scope_removes_the_placement_of_a_type()
    {
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();
        var typeId = $"reset.assigned.{Guid.NewGuid():N}";
        var poolId = $"reset-pool-{Guid.NewGuid():N}"[..24];
        await SeedPoolAssignmentAsync(e2eFactory.Services, typeId, poolId);
        await factory.AwaitAppliedAsync(e2eFactory.Services);
        var assignments = e2eFactory.Services.GetRequiredService<IPoolAssignments>();
        assignments.PoolOf(typeId).Should().Be(poolId, "the assignment reaches the running generation before the reset");

        (await client.PostAsync("/api/test/reset?scope=all", null)).EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync(e2eFactory.Services);

        assignments.PoolOf(typeId).Should().BeNull("scope=all truncates the pools and the placements, and a type with no row is unplaced");
    }

    [Fact]
    public async Task Both_scopes_keep_the_pool_certificate_authority_so_a_backend_started_after_the_reset_trusts_the_silos_certified_before_it()
    {
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();
        var issuedBefore = await e2eFactory.Services.GetRequiredService<IPoolCertificateAuthority>().IssueBackendClientAsync(CancellationToken.None);

        foreach (var path in new[] { "/api/test/reset", "/api/test/reset?scope=all" })
        {
            (await client.PostAsync(path, null)).EnsureSuccessStatusCode();

            var restartedAuthority = new PoolCertificateAuthority(e2eFactory.Services.GetRequiredService<PoolCaStore>(), TimeProvider.System);
            var issuedAfter = await restartedAuthority.IssueBackendClientAsync(CancellationToken.None);
            issuedAfter.CaCertificate.Should().Equal(issuedBefore.CaCertificate,
                $"{path} must not drop the authority the running pool's silo was certified by, or the next backend start mints another and refuses that silo");
        }
    }

    [Fact]
    public async Task A_reset_of_every_scope_keeps_the_default_pool_and_its_token_and_removes_every_other_pool()
    {
        var token = PoolTokens.Generate();
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E").UseSetting("E2E:PoolToken", token.Raw));
        using var client = e2eFactory.CreateClient();
        (await client.PostAsync("/api/test/plugins/pools/default", null)).EnsureSuccessStatusCode();
        var otherPoolId = $"reset-pool-{Guid.NewGuid():N}"[..24];
        await SeedPoolAssignmentAsync(e2eFactory.Services, $"reset.assigned.{Guid.NewGuid():N}", otherPoolId);

        (await client.PostAsync("/api/test/reset?scope=all", null)).EnsureSuccessStatusCode();

        using (var scope = e2eFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await PoolTokenOwners.FindAsync(db, token.Raw, CancellationToken.None)).Should().Be(new PoolOwner("default", token.Hash),
                "the default pool's process outlives the reset, and a token the backend no longer knows ends it with exit code 5");
            (await db.PluginPools.AnyAsync(pool => pool.Id == otherPoolId)).Should().BeFalse();
        }

        (await client.PostAsync("/api/test/plugins/pools/default", null)).EnsureSuccessStatusCode();
        using (var scope = e2eFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await PoolTokenOwners.FindAsync(db, token.Raw, CancellationToken.None)).Should().Be(new PoolOwner("default", token.Hash),
                "seeding again after the reset finds the kept row and leaves its token");
            (await db.PluginPools.SingleAsync(pool => pool.IsDefault)).Id.Should().Be("default");
        }
    }

    private static async Task SeedPoolAssignmentAsync(IServiceProvider services, string typeId, string poolId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Add(new PluginPool(poolId, "Reset pool", "hash", DateTimeOffset.UtcNow));
        db.Add(new PluginPoolAssignment(typeId, poolId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Reset_preserves_the_workload_instance_row_and_truncates_the_workload_tables_around_it()
    {
        var instanceId = Guid.NewGuid();
        var volumeId = Guid.NewGuid();
        await SeedWorkloadRowsAsync(instanceId, volumeId);

        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        var resetResponse = await client.PostAsync("/api/test/reset", null);
        resetResponse.EnsureSuccessStatusCode();

        using (var scope = e2eFactory.Services.CreateScope())
        {
            var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();

            (await workloads.WorkloadInstances.AnyAsync(instance => instance.Id == instanceId))
                .Should().BeTrue(
                    "the exemption list names the instance table through the configured schema, and the tables moved");

            (await workloads.RetainedVolumes.AnyAsync(volume => volume.Id == volumeId))
                .Should().BeFalse("only the instance table is substrate; the rest of the schema is truncated");
        }

        var wipeResponse = await client.PostAsync("/api/test/reset?scope=all", null);
        wipeResponse.EnsureSuccessStatusCode();

        using (var scope = e2eFactory.Services.CreateScope())
        {
            var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
            (await workloads.WorkloadInstances.AnyAsync(instance => instance.Id == instanceId))
                .Should().BeFalse("scope=all keeps nothing but the runtime settings and the installation identity");
        }
    }

    [Fact]
    public async Task Reset_keeps_the_installation_identity_in_both_scopes()
    {
        string before;
        using (var scope = factory.Services.CreateScope())
        {
            before = await scope.ServiceProvider.GetRequiredService<IWorkloadInstallationIdentity>()
                .GetInstallationIdAsync();
        }

        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        foreach (var path in new[] { "/api/test/reset", "/api/test/reset?scope=all" })
        {
            (await client.PostAsync(path, null)).EnsureSuccessStatusCode();

            using var scope = e2eFactory.Services.CreateScope();
            var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
            (await workloads.WorkloadInstallation.Select(row => row.InstallationId).SingleOrDefaultAsync())
                .Should().Be(before,
                    $"{path} must not re-mint the id every running container is labelled with — a new one "
                    + "turns them all foreign, and the orphan purge then refuses to free the simulator's port");
        }
    }

    [Fact]
    public async Task Reset_preserves_the_install_records_and_scope_all_truncates_them()
    {
        var pluginTypeId = $"reset-spec-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var now = DateTimeOffset.UtcNow;
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), now));
            await db.SaveChangesAsync();

            var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
            workloads.WorkloadGroups.Add(WorkloadGroup.Record(pluginTypeId, "reset-spec-source", "1.0.0", now));
            await workloads.SaveChangesAsync();
        }

        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        (await client.PostAsync("/api/test/reset", null)).EnsureSuccessStatusCode();
        await AssertInstallRecordsAsync(e2eFactory, pluginTypeId, present: true,
            "a default-scope reset keeps the installed version: without it the module resolves no manifest, the "
            + "workload HOLDs, parameter edits answer 404 and auto-update has no source to follow");

        (await client.PostAsync("/api/test/reset?scope=all", null)).EnsureSuccessStatusCode();
        await AssertInstallRecordsAsync(e2eFactory, pluginTypeId, present: false,
            "scope=all truncates the integration substrate, install records included");
    }

    [Fact]
    public async Task Seeded_marketplace_instance_carries_the_install_record_auto_update_follows()
    {
        var adminId = await factory.CreateUserAsync("seed-instance-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        var pluginTypeId = $"seed-instance-{Guid.NewGuid():N}";
        var seeded = await client.PostAsJsonAsync("/api/test/plugins/marketplace/seed-repository", new
        {
            slug = $"seed-instance/{pluginTypeId}",
            pluginTypeId,
            version = "1.0.0",
        });
        seeded.EnsureSuccessStatusCode();
        var repositoryId = (await seeded.Content.ReadFromJsonAsync<SeededRepository>())!.RepositoryId;

        (await client.PostAsJsonAsync("/api/test/plugins/marketplace/seed-instance", new
        {
            repositoryId,
            pluginTypeId,
            displayName = "Seeded",
            version = "1.0.0",
            isEnabled = false,
        })).EnsureSuccessStatusCode();

        var subscribe = await client.PostAsJsonAsync(
            $"/api/plugins/types/{pluginTypeId}/auto-update", new { mode = "FollowLatestPatch" });

        subscribe.IsSuccessStatusCode.Should().BeTrue(
            "the seed stands in for an install, and auto-update refuses a plugin with no install record: {0}",
            await subscribe.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Reset_waits_for_a_reader_without_holding_a_table_that_reader_reads_next()
    {
        using var e2eFactory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("E2E"));
        using var client = e2eFactory.CreateClient();

        await using var reader = new NpgsqlConnection(factory.PostgresConnectionString);
        await reader.OpenAsync();
        await using var readerTransaction = await reader.BeginTransactionAsync();
        await ExecuteAsync(reader, readerTransaction, "LOCK TABLE automation.workflows IN ACCESS SHARE MODE");

        var reset = client.PostAsync("/api/test/reset", null);
        await Waits.UntilAsync(
            () => IsWaitingForExclusiveLockAsync("automation.workflows"),
            "the reset queues for the table the reader holds");

        await ExecuteAsync(reader, readerTransaction, "LOCK TABLE automation.workflow_versions IN ACCESS SHARE MODE");
        await readerTransaction.CommitAsync();

        (await reset).EnsureSuccessStatusCode();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> IsWaitingForExclusiveLockAsync(string table)
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation = @table::regclass AND mode = 'AccessExclusiveLock' AND NOT granted)",
            connection);
        command.Parameters.AddWithValue("table", table);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private sealed record SeededRepository(Guid RepositoryId);

    private static async Task AssertInstallRecordsAsync(
        WebApplicationFactory<Program> e2eFactory, string pluginTypeId, bool present, string because)
    {
        using var scope = e2eFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();

        (await db.PluginInstallations.AnyAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(present, because);
        (await workloads.WorkloadGroups.AnyAsync(row => row.GroupId == pluginTypeId)).Should().Be(present, because);
    }

    private async Task SeedWorkloadRowsAsync(Guid instanceId, Guid volumeId)
    {
        using var scope = factory.Services.CreateScope();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        var now = DateTimeOffset.UtcNow;
        var moduleInstanceId = Guid.NewGuid();

        workloads.WorkloadInstances.Add(WorkloadInstance.Create(
            instanceId, moduleInstanceId, "reset-spec.plugin", "reset-spec-workload", now));

        workloads.RetainedVolumes.Add(RetainedVolume.Record(
            volumeId, "reset-spec.plugin", "reset-spec-workload", "state", "pvc-reset-spec", "1Gi",
            VolumeCriticality.Critical, null, KubernetesProvider.Id, RetainedVolumeSchemeId.Kubernetes,
            moduleInstanceId, instanceId, now));

        await workloads.SaveChangesAsync();
    }

    private async Task CorruptAdministratorRolePermissionsAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        dbContext.RolePermissions.RemoveRange(await dbContext.RolePermissions
            .Where(entity => entity.RoleId == SeedIds.AdministratorRoleId)
            .ToListAsync());
        await dbContext.SaveChangesAsync();
    }

    private async Task AssertAdministratorHasEveryPermissionAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var permissionCodes = await dbContext.RolePermissions
            .Where(entity => entity.RoleId == SeedIds.AdministratorRoleId)
            .Select(entity => entity.Permission.Code)
            .ToArrayAsync();

        permissionCodes.Should().BeEquivalentTo(PermissionCodes.All);
    }

    private static async Task<Guid> CreateVirtualDevicesPluginAsync(HttpClient client, string displayName)
    {
        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "virtual-devices",
            displayName,
            true,
            new Dictionary<string, string>
            {
                ["BaseUrl"] = "http://virtual-devices.test",
                ["ApiKey"] = "",
                ["ClientId"] = "integration-test",
                ["ReconnectDelaySeconds"] = "1",
                ["AutoResyncOnStart"] = "false"
            }));
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        created.Should().NotBeNull();
        return created!.Id;
    }

    private static Task WaitUntilRunningAsync(IPluginInstanceManager plugins, Guid instanceId) =>
        Waits.UntilAsync(() => plugins.GetInputPlugin(instanceId) is not null, "the created instance is dispatchable as an input plugin");

    private static async Task TriggerResyncAsync(HttpClient client, Guid instanceId)
    {
        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/resync", null);
        response.EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> HandleVirtualDevicesRequest(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/api/devices", StringComparison.OrdinalIgnoreCase))
        {
            const string devicesJson = """
            [
              {
                "sourceId": "reset-resync-light",
                "friendlyName": "Reset Resync Light",
                "deviceType": "Light",
                "online": true,
                "state": { "state": "OFF", "brightness": 50 },
                "features": null,
                "room": null,
                "tags": [],
                "metadata": null,
                "createdAtUtc": "2026-05-12T00:00:00Z",
                "updatedAtUtc": "2026-05-12T00:00:00Z"
              }
            ]
            """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(devicesJson, Encoding.UTF8, "application/json")
            });
        }

        if (path.EndsWith("/api/events", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(new BlockingEventStream())
            });
        }

        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
        {
            RequestMessage = request
        });
    }

    private sealed class BlockingEventStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
