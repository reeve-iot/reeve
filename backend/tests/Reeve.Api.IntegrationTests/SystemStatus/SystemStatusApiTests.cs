using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.IntegrationTests.SystemStatus;

[Collection("IntegrationTests")]
public sealed class SystemStatusApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public SystemStatusApiTests(ReeveApiFactory factory)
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
    public async Task Status_requires_an_access_token()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Status_returns_only_boxes_the_viewer_may_see()
    {
        var adminId = await factory.CreateUserAsync("system-status-filtered-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        status.Should().NotBeNull();
        status!.Boxes.Select(box => box.Id).Should().Contain("security");
        status.Boxes.Select(box => box.Id).Should().NotContain("cluster").And.NotContain("plugins");
    }

    [Fact]
    public async Task RemoveReplica_refuses_the_current_recovery_identity()
    {
        var recoveryId = factory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;

        var response = await client.DeleteAsync($"/api/system/replicas/{Uri.EscapeDataString(recoveryId)}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Logs_returns_the_local_tail_for_the_recovery_identity()
    {
        var recoveryId = factory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;

        var response = await client.GetAsync($"/api/system/replicas/{Uri.EscapeDataString(recoveryId)}/logs");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var logs = await response.Content.ReadFromJsonAsync<SystemReplicaLogsResponse>();
        logs.Should().NotBeNull();
        logs!.ReplicaId.Should().Be(recoveryId);
    }

    [Fact]
    public async Task Removal_and_logs_require_home_manage()
    {
        var recoveryId = factory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var removal = await client.DeleteAsync($"/api/system/replicas/{Uri.EscapeDataString(recoveryId)}");
        var logs = await client.GetAsync($"/api/system/replicas/{Uri.EscapeDataString(recoveryId)}/logs");

        removal.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        logs.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Status_does_not_include_devices_box_for_devices_view_only()
    {
        var residentId = await factory.CreateUserAsync("system-status-devices-view-only", SeedIds.ReadOnlyViewerRoleId);
        TestAuthHandler.UserId = residentId;
        foreach (var permission in PermissionCodes.All.Where(code => code != PermissionCodes.DevicesView))
            TestAuthHandler.ExcludedPermissions.Add(permission);

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        status.Should().NotBeNull();
        status!.Boxes.Should().BeEmpty();

        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var permission in PermissionCodes.All.Where(code => code != PermissionCodes.DevicesManage))
            TestAuthHandler.ExcludedPermissions.Add(permission);

        var managerStatus = await GetStatusAsync(client);

        managerStatus.Boxes.Select(box => box.Id).Should().Equal("devices");
    }

    [Fact]
    public async Task Status_does_not_add_a_gateway_box_when_integrations_permission_is_missing()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        status.Should().NotBeNull();
        status!.Boxes.Select(box => box.Id).Should().NotContain("gateway");
    }

    [Fact]
    public async Task Single_node_status_aggregates_only_the_recovery_replica_id()
    {
        var recoveryId = factory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;
        var mqttId = factory.Services.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>().ReplicaId;

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        var cluster = status!.Boxes.Single(box => box.Id == "cluster");
        var detail = cluster.Detail.Should().BeOfType<JsonElement>().Subject;
        var ids = detail.GetProperty("replicas").EnumerateArray()
            .Select(replica => replica.GetProperty("replicaId").GetString()).ToArray();
        ids.Should().Equal(recoveryId);
        if (!string.Equals(recoveryId, mqttId, StringComparison.Ordinal))
            ids.Should().NotContain(mqttId);
    }

    [Fact]
    public async Task Plugins_box_counts_the_instances_the_instances_page_lists()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("status-plugin-count", SeedIds.AdministratorRoleId);
        await factory.CreatePluginInstanceAsync("virtual-devices", "Virtual Devices", true);

        var listed = await client.GetFromJsonAsync<List<PluginInstanceResponse>>("/api/plugins/instances");
        var status = await client.GetFromJsonAsync<SystemStatusResponse>("/api/system/status");

        var plugins = status!.Boxes.Single(box => box.Id == "plugins");
        plugins.Fact.Should().NotStartWith("Status reports missing", "the box speaks a count only when every replica has reported");
        var detail = plugins.Detail.Should().BeOfType<JsonElement>().Subject;
        var affected = new[] { "faults", "waitingForSecrets" }
            .SelectMany(name => detail.GetProperty(name).EnumerateArray())
            .Select(item => item.GetProperty("instanceId").GetGuid())
            .Distinct()
            .Count();
        var enabled = listed!.Count(instance => instance.IsEnabled);
        plugins.Fact.Should().StartWith($"{enabled - affected} instance", "System status and the Instances page count the same instances");
    }

    [Fact]
    public async Task Status_key_ring_box_exposes_shared_key_metadata()
    {
        var response = await client.GetAsync("/api/system/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        var keyRing = status!.Boxes.Single(box => box.Id == "security");
        var detail = keyRing.Detail.Should().BeOfType<JsonElement>().Subject;

        detail.TryGetProperty("keyCount", out _).Should().BeTrue();
        detail.TryGetProperty("keysUsingOlderKek", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Status_device_box_counts_only_alerts_in_a_personal_token_device_scope()
    {
        var userId = await factory.CreateUserAsync("system-status-scoped-alerts", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = userId;
        var visibleDevice = await factory.CreateDeviceAsync("status/scope-visible", "Visible", null, controllable: false);
        var hiddenDevice = await factory.CreateDeviceAsync("status/scope-hidden", "Hidden", null, controllable: false);
        await factory.RaiseDeviceDependenciesBrokenAsync(visibleDevice);
        await factory.RaiseDeviceDependenciesBrokenAsync(hiddenDevice);
        await RecordOfflineByHostAsync(visibleDevice, hiddenDevice);

        var unscopedBox = (await GetStatusAsync(client)).Boxes.Single(box => box.Id == "devices");
        unscopedBox.Fact.Should().Contain("2 items need attention").And.Contain("unreachable");

        var issueRequest = new CreatePersonalAccessTokenRequest("status-device-scope", null,
            new PatScopePayload([PermissionCodes.DevicesManage, PermissionCodes.DevicesView], new PatDeviceFilterPayload("devices", null, [visibleDevice])));
        var createResponse = await client.PostAsJsonAsync("/api/users/me/tokens", issueRequest);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var token = await createResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        using var scopedClient = factory.CreateClient();
        scopedClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {token!.Token}");

        var deviceBox = (await GetStatusAsync(scopedClient)).Boxes.Single(box => box.Id == "devices");
        deviceBox.Fact.Should().Contain("1 item needs attention");
        deviceBox.Fact.Should().StartWith("1 of 1 device unreachable", "the count goes through the same device scope as the alerts");
        deviceBox.Alerts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_reconciliation_pass_keeps_a_device_alert_that_an_open_finding_backs()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("system-status-reconciled-alerts", SeedIds.AdministratorRoleId);
        var device = await factory.CreateDeviceAsync("status/reconcile-backed", "Backed", null, controllable: false);
        await factory.RaiseDeviceDependenciesBrokenAsync(device);

        await ReconcileDeviceAlertsAsync();

        (await AlertedDevicesAsync()).Should().Equal(device);
    }

    private async Task<Guid[]> AlertedDevicesAsync() =>
        (await GetStatusAsync(client)).Boxes.Single(box => box.Id == "devices").Alerts!
            .Select(alert => Guid.Parse(alert.Parameters["deviceId"])).ToArray();

    private async Task RecordOfflineByHostAsync(params Guid[] deviceIds)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
            db.DeviceSources.Where(source => deviceIds.Contains(Microsoft.EntityFrameworkCore.EF.Property<Guid>(source, "LogicalDeviceId"))),
            update => update.SetProperty(source => source.Health, SourceHealth.Offline).SetProperty(source => source.OfflineByHost, true));
    }

    [Fact]
    public async Task Status_reads_multiple_workload_volume_statuses_without_overlapping_calls()
    {
        var pluginId = await factory.CreatePluginInstanceAsync("status-volume-reader", "status-volume-reader");
        using (var scope = factory.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            await repository.AddAsync(WorkloadInstance.Create(Guid.NewGuid(), pluginId, "status-volume-reader", "one", factory.Clock.UtcNow));
            await repository.AddAsync(WorkloadInstance.Create(Guid.NewGuid(), pluginId, "status-volume-reader", "two", factory.Clock.UtcNow));
        }
        var status = await GetStatusAsync(client);

        var workloads = status.Boxes.Single(box => box.Id == "workloads");
        workloads.State.Should().NotBe("Unavailable");
        workloads.Detail.Should().BeOfType<JsonElement>().Subject.GetProperty("volumes").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task A_stalled_deploy_puts_the_workloads_box_in_attention_with_its_reason()
    {
        const string stalled = "Deploy stalled for over 10 min: 0/1 ready. Pod not ready: Unschedulable: 0/1 nodes are available.";
        var pluginId = await factory.CreatePluginInstanceAsync("status-stalled-deploy", "status-stalled-deploy");
        using (var scope = factory.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            var stuck = WorkloadInstance.Create(Guid.NewGuid(), pluginId, "status-stalled-deploy", "stuck", factory.Clock.UtcNow);
            stuck.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, factory.Clock.UtcNow);
            stuck.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.Provisioning, stalled, factory.Clock.UtcNow);
            await repository.AddAsync(stuck);
            var starting = WorkloadInstance.Create(Guid.NewGuid(), pluginId, "status-stalled-deploy", "starting", factory.Clock.UtcNow);
            starting.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, factory.Clock.UtcNow);
            await repository.AddAsync(starting);
        }

        var workloads = (await GetStatusAsync(client)).Boxes.Single(box => box.Id == "workloads");

        workloads.State.Should().Be("Attention");
        workloads.Fact.Should().StartWith("1 workload needs attention");
        var rows = workloads.Detail.Should().BeOfType<JsonElement>().Subject.GetProperty("workloads").EnumerateArray().ToArray();
        var stuckRow = rows.Single(row => row.GetProperty("workloadId").GetString() == "stuck");
        stuckRow.GetProperty("needsAttention").GetBoolean().Should().BeTrue();
        stuckRow.GetProperty("stateMessage").GetString().Should().Be(stalled);
        rows.Single(row => row.GetProperty("workloadId").GetString() == "starting").GetProperty("needsAttention").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Automations_box_does_not_count_device_dependency_alerts()
    {
        var device = await factory.CreateDeviceAsync("status/automation-filter", "Dependency", null, controllable: false);
        await factory.RaiseDeviceDependenciesBrokenAsync(device);

        var response = await client.GetAsync("/api/system/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<SystemStatusResponse>();
        var automationBox = status!.Boxes.Single(box => box.Id == "automations");
        automationBox.State.Should().Be("Ok");
        automationBox.Fact.Should().Be("No items need attention");
    }

    [Fact]
    public async Task Status_names_the_managed_features_and_the_newest_refused_configuration_for_home_manage()
    {
        var older = new ManagedConfigurationError("egress", "Entries:0:Kind must be Host", factory.Clock.UtcNow.AddMinutes(-5));
        var newer = new ManagedConfigurationError("egress", "Entries:1:Kind must be Host", factory.Clock.UtcNow);
        using var host = ManagedHost(["egress"], [older, newer]);

        var status = await GetStatusAsync(host.CreateClient());

        status.ManagedFeatures.Should().Equal("egress");
        status.ConfigurationError.Should().NotBeNull();
        status.ConfigurationError!.Feature.Should().Be("egress");
        status.ConfigurationError.Reason.Should().Be(newer.Reason);
        status.ConfigurationError.AtUtc.Should().Be(newer.AtUtc);
    }

    [Fact]
    public async Task Status_leaves_out_the_managed_members_when_nothing_is_managed()
    {
        using var host = ManagedHost([], []);

        var status = await GetStatusAsync(host.CreateClient());

        status.ManagedFeatures.Should().BeNull();
        status.ConfigurationError.Should().BeNull();
    }

    [Fact]
    public async Task Status_leaves_out_the_managed_members_without_home_manage()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        using var host = ManagedHost(["egress"], [new ManagedConfigurationError("egress", "refused", factory.Clock.UtcNow)]);

        var status = await GetStatusAsync(host.CreateClient());

        status.ManagedFeatures.Should().BeNull();
        status.ConfigurationError.Should().BeNull();
    }

    [Fact]
    public async Task Status_returns_the_configuration_error_another_replica_reports()
    {
        var self = factory.Services.GetRequiredService<IRecoveryReplicaIdentity>().ReplicaId;
        var remoteError = new ManagedConfigurationError("egress", "refused on the other replica", factory.Clock.UtcNow);
        var report = new ReplicaStatusReport("reeve-remote", "1.0.0", factory.Clock.UtcNow, false, null, true, [], [], true, [], 0,
            factory.Clock.UtcNow, factory.Clock.UtcNow, [], null, null, [remoteError]);
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(ReplicaRoster.Compose(self, true, [],
            [new ReplicaMember("reeve-remote", "1.0.0", factory.Clock.UtcNow)],
            new Dictionary<string, ReplicaStatusReport> { ["reeve-remote"] = report }, factory.Clock.UtcNow, TimeSpan.FromMinutes(5)));
        using var host = ManagedHost(["egress"], [], roster);

        var status = await GetStatusAsync(host.CreateClient());

        status.ConfigurationError.Should().NotBeNull();
        status.ConfigurationError!.Reason.Should().Be(remoteError.Reason);
    }

    [Fact]
    public async Task Status_returns_the_own_configuration_error_when_the_replica_list_cannot_be_read()
    {
        var own = new ManagedConfigurationError("egress", "refused here", factory.Clock.UtcNow);
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ThrowsAsyncForAnyArgs<ReplicaRoster>(new InvalidOperationException("roster unreadable"));
        using var host = ManagedHost(["egress"], [own], roster);

        var status = await GetStatusAsync(host.CreateClient());

        status.ManagedFeatures.Should().Equal("egress");
        status.ConfigurationError.Should().NotBeNull();
        status.ConfigurationError!.Reason.Should().Be(own.Reason);
    }

    [Fact]
    public async Task Status_shows_the_scripting_switch_when_the_deployment_declares_the_capabilities()
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(CapabilitySwitches.CSharpScripting).Returns(false);
        capabilities.IsManaged.Returns(true);
        using var host = ManagedHost(["capabilities"], [], capabilities: capabilities);

        var status = await GetStatusAsync(host.CreateClient());

        status.Capabilities.Should().NotBeNull();
        status.Capabilities!.CSharpScripting.Should().BeFalse();
    }

    [Fact]
    public async Task Status_shows_the_switches_a_changed_declaration_applies_at_the_next_restart()
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);
        capabilities.IsManaged.Returns(true);
        var afterRestart = Substitute.For<IDeploymentCapabilities>();
        afterRestart.IsOn(Arg.Any<CapabilitySwitch>()).Returns(call => call.Arg<CapabilitySwitch>() != CapabilitySwitches.CSharpScripting);
        var declared = Substitute.For<IDeclaredCapabilities>();
        declared.AfterRestart.Returns(afterRestart);
        using var host = ManagedHost(["capabilities"], [], capabilities: capabilities, declared: declared);

        var status = await GetStatusAsync(host.CreateClient());

        status.Capabilities!.CSharpScripting.Should().BeTrue();
        status.CapabilitiesAfterRestart.Should().NotBeNull();
        status.CapabilitiesAfterRestart!.CSharpScripting.Should().BeFalse();
        status.CapabilitiesAfterRestart.PluginInstall.Should().BeTrue();
    }

    [Fact]
    public async Task Status_shows_the_switches_of_a_capabilities_section_added_after_the_start()
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);
        capabilities.IsManaged.Returns(false);
        var afterRestart = Substitute.For<IDeploymentCapabilities>();
        afterRestart.IsOn(Arg.Any<CapabilitySwitch>()).Returns(call => call.Arg<CapabilitySwitch>() != CapabilitySwitches.CSharpScripting);
        var declared = Substitute.For<IDeclaredCapabilities>();
        declared.AfterRestart.Returns(afterRestart);
        using var host = ManagedHost([], [], capabilities: capabilities, declared: declared);

        var status = await GetStatusAsync(host.CreateClient());

        status.Capabilities!.CSharpScripting.Should().BeTrue();
        status.CapabilitiesAfterRestart!.CSharpScripting.Should().BeFalse();
    }

    [Fact]
    public async Task Status_leaves_out_the_switches_after_restart_when_the_declaration_agrees_with_those_in_force()
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);
        capabilities.IsManaged.Returns(true);
        var declared = Substitute.For<IDeclaredCapabilities>();
        declared.AfterRestart.Returns((IDeploymentCapabilities?)null);
        using var host = ManagedHost(["capabilities"], [], capabilities: capabilities, declared: declared);

        var status = await GetStatusAsync(host.CreateClient());

        status.Capabilities.Should().NotBeNull();
        status.CapabilitiesAfterRestart.Should().BeNull();
    }

    [Fact]
    public async Task Status_leaves_out_the_capabilities_when_the_deployment_declares_none()
    {
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(CapabilitySwitches.CSharpScripting).Returns(true);
        capabilities.IsManaged.Returns(false);
        using var host = ManagedHost(["egress"], [], capabilities: capabilities);

        var status = await GetStatusAsync(host.CreateClient());

        status.Capabilities.Should().BeNull();
    }

    private WebApplicationFactory<Program> ManagedHost(string[] features, ManagedConfigurationError[] open, IReplicaRosterReader? roster = null, IDeploymentCapabilities? capabilities = null,
        IDeclaredCapabilities? declared = null)
    {
        var managed = Substitute.For<IManagedFeatures>();
        managed.Keys.Returns(features);
        var errors = Substitute.For<IManagedConfigurationErrors>();
        errors.Open.Returns(open);
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IManagedFeatures>();
            services.RemoveAll<IManagedConfigurationErrors>();
            services.AddSingleton(managed);
            services.AddSingleton(errors);
            if (capabilities is not null)
            {
                services.RemoveAll<IDeploymentCapabilities>();
                services.AddSingleton(capabilities);
            }

            if (declared is not null)
            {
                services.RemoveAll<IDeclaredCapabilities>();
                services.AddSingleton(declared);
            }

            if (roster is null) return;
            services.RemoveAll<IReplicaRosterReader>();
            services.AddSingleton(roster);
        }));
    }

    private static async Task<SystemStatusResponse> GetStatusAsync(HttpClient caller)
    {
        var response = await caller.GetAsync("/api/system/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<SystemStatusResponse>())!;
    }

    private async Task ReconcileDeviceAlertsAsync()
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDeviceModelAlerts>().ReconcileAsync(CancellationToken.None);
        await factory.Services.GetRequiredService<CoalescingAlertRegistry>().FlushAsync(CancellationToken.None);
    }
}
