using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.ClusterHost.Access;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Api.IntegrationTests.ClusterHost.Settings;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Requests;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Workloads.Reconciling;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using Reeve.Api.IntegrationTests.ClusterHost.Automations;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class WorkloadSettingsAcrossThreeReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string VirtualDevices = "virtual-devices";
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        factory.Clock.Reset();
        host.Dispose();
    }

    [Fact]
    public async Task A_plugin_type_uninstalled_on_A_reads_uninstalled_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        var admin = await AdministratorAsync("plugin-type");
        var typeId = $"acme-agent-{Guid.NewGuid():N}";
        await PluginUninstallTypeApiTests.SeedInstallationAsync(factory, typeId, admin);
        await factory.AwaitAppliedAsync();
        var key = PluginTypeState.Fold(typeId);
        bool Installed(IServiceProvider peer) => PinnedRead.Read<PluginTypeState, bool>(
            peer, PluginTypeCatchUp.AggregateType, state => state.Types.TryGetValue(key, out var entry) && entry.IsInstalled);
        foreach (var peer in peers)
        {
            Installed(peer.Services).Should().BeTrue("the installation was applied before the write");
        }

        var response = await WriteAsync(() => host.DeleteAsync($"/api/plugins/types/{typeId}"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var peer in peers)
        {
            Installed(peer.Services).Should().BeFalse("the acknowledged uninstall is in the generation the peer serves");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task An_acknowledged_plugin_type_uninstall_is_not_listed_or_creatable_on_a_peer()
    {
        var peers = await BeginAsync();
        var admin = await AdministratorAsync("plugin-type-request");
        var typeId = $"acme-agent-{Guid.NewGuid():N}";
        foreach (var services in peers.Select(peer => peer.Services).Append(factory.Services))
            services.GetRequiredService<PluginRegistry>().TryRegister(
                new StubInstalledPluginFactory(typeId, []), PluginFactoryOrigin.HotNativeInstall, "1.0.0").Should().BeTrue();
        await PluginUninstallTypeApiTests.SeedInstallationAsync(factory, typeId, admin);
        await factory.AwaitAppliedAsync();
        var peer = peers[0];

        using (await peer.Services.GetRequiredService<PluginTypeActivationGate>().EnterAsync(typeId, CancellationToken.None))
        {
            var response = await WriteAsync(() => host.DeleteAsync($"/api/plugins/types/{typeId}"));
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);

            var listed = await peer.Client.GetFromJsonAsync<List<PluginTypeResponse>>("/api/plugins/types");
            var create = await peer.Client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
                typeId, "probe", false, Config: new Dictionary<string, string>(StringComparer.Ordinal), Grant: null, DeploymentParameters: null));

            listed!.Select(type => type.PluginTypeId).Should().NotContain(typeId);
            create.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_plugin_instance_disabled_on_A_is_not_dispatched_to_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("plugin-instance");
        var instance = await RunningInstanceAsync(peers);

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            $"/api/plugins/instances/{instance}/enabled", new SetPluginInstanceEnabledRequest(false)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var peer in peers)
        {
            PinnedRead.Read<PluginInstanceState, bool>(
                peer.Services, PluginInstanceConvergence.AggregateType, state => state.KeyState(instance).IsEnabled)
                .Should().BeFalse("the peer serves the generation that holds the disabled row");
            Manager(peer.Services).GetPlugin(instance).Should().BeNull("dispatch refuses an instance its row no longer enables");
        }

        foreach (var peer in peers)
        {
            await Waits.UntilAsync(() => !Manager(peer.Services).IsInstanceRunning(instance), "the peer stops the disabled instance");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_grant_revoked_on_A_is_never_dispatched_into_the_old_instance_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("plugin-grant");
        var instance = await RunningInstanceAsync(peers);
        var before = peers.Select(peer => Manager(peer.Services).GetPlugin(instance)).ToArray();
        before.Should().NotBeEmpty().And.OnlyContain(plugin => plugin != null, "every peer runs the instance on the grant it started with");
        foreach (var peer in peers)
        {
            HoldsHttpOutbound(peer.Services, instance).Should().BeTrue("the instance started on what the type requests");
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            $"/api/plugins/types/{VirtualDevices}/permissions", new UpdatePluginPermissionsRequest([], [], [])));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            var granted = PinnedRead.Read<PluginGrantState, string[]>(
                peer.Services, PluginGrantConvergence.AggregateType,
                state => [.. state.KeyState(VirtualDevices).ByRepository.Values.SelectMany(row => row.Codes)]);
            granted.Should().BeEmpty("the peer serves the generation that holds the revocation");
            var answered = Manager(peer.Services).GetPlugin(instance);
            (answered is null || !ReferenceEquals(answered, before[i])).Should().BeTrue(
                "the old instance is wired on a grant the peer's generation no longer holds");
        }

        foreach (var peer in peers)
        {
            await Waits.UntilAsync(() => !HoldsHttpOutbound(peer.Services, instance), "the peer rebuilds the instance on the new grant");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_device_renamed_on_A_has_the_new_name_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Light", "kitchen", null, plugin, "ext-1");
        await factory.AwaitAppliedAsync();
        foreach (var peer in peers)
        {
            NameOf(peer.Services, device).Should().Be("kitchen");
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            $"api/logical-devices/{device}/name", new RenameLogicalDeviceRequest("galley")));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var peer in peers)
        {
            NameOf(peer.Services, device).Should().Be("galley");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_role_permission_removed_on_A_is_refused_on_B_and_C_when_acknowledged()
    {
        var world = await AccessReconcilerReplicaTests.PrepareAsync(factory);
        var peers = await BeginAsync(reset: false);
        await factory.AwaitAppliedAsync();
        foreach (var peer in peers)
        {
            (await AccessReconcilerReplicaTests.DeviceStatusAsync(peer, world.Member, world.Device)).Should().Be(HttpStatusCode.OK);
        }

        var response = await WriteAsync(() => AccessReconcilerReplicaTests.AsAsync(world.Admin, () => host.PutAsJsonAsync(
            $"api/admin/roles/{world.Role}", new UpdateAdminRoleRequest("Access viewers", "Views devices", []))));

        response.EnsureSuccessStatusCode();
        foreach (var peer in peers)
        {
            (await AccessReconcilerReplicaTests.DeviceStatusAsync(peer, world.Member, world.Device))
                .Should().Be(HttpStatusCode.NotFound, "the peer's request is pinned at the read index of the acknowledged write");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_helper_edited_on_A_is_the_graph_B_and_C_dispatch_from_when_acknowledged()
    {
        var peers = await BeginAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        factory.Clock.Reset();
        var kitchen = await HelperReconcilerReplicaTests.CreateDeviceAsync(factory, "kitchen");
        var pantry = await HelperReconcilerReplicaTests.CreateDeviceAsync(factory, "pantry");
        var helper = await HelperReconcilerReplicaTests.CreateHelperAsync(host, "warm", "kitchen");
        await factory.AwaitAppliedAsync();
        foreach (var peer in peers)
        {
            var recorder = RecorderOf(peer);
            (await HelperReconcilerReplicaTests.ReportAsync(peer, recorder, kitchen)).Should().Equal(helper);
            (await HelperReconcilerReplicaTests.ReportAsync(peer, recorder, pantry)).Should().BeEmpty();
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            $"api/helpers/{helper}", new UpdateHelperRequest("warm", null, ExpressionBody: HelperReconcilerReplicaTests.Body("pantry"))));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var peer in peers)
        {
            var recorder = RecorderOf(peer);
            (await HelperReconcilerReplicaTests.ReportAsync(peer, recorder, kitchen)).Should().BeEmpty(
                "the edit moved the helper's dependency off kitchen");
            (await HelperReconcilerReplicaTests.ReportAsync(peer, recorder, pantry)).Should().Equal(helper);
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_automation_created_on_A_is_in_the_state_B_and_C_serve_and_is_armed_there()
    {
        var peers = await BeginAsync();
        await factory.SeedHouseholdMemberAsync();
        var workflow = await WorkflowAsync("Armed");
        await factory.AwaitAppliedAsync();

        var response = await WriteAsync(() => host.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Pulse", null, workflow, null, [new CreateAutomationTriggerRequest(RecordingTriggerFactory.TypeId, "{}")])));

        var created = (await response.Content.ReadFromJsonAsync<AutomationResponse>())!;
        var trigger = created.Triggers.Single().Id;
        foreach (var peer in peers)
        {
            PinnedRead.Read<AutomationState, bool>(
                peer.Services, AutomationReconciler.Type, state => state.EnabledTriggers.Any(row => row.Id == trigger))
                .Should().BeTrue("the peer serves the generation that holds the new trigger");
        }

        var hosts = peers.Select(peer => peer.Services).Append(factory.Services).ToArray();
        var owner = await UnitKinds.WaitForHolderAsync(hosts, TriggerHostOwnedUnit.Key);
        await Waits.UntilAsync(
            () => ClusterAcceptanceFactory.TriggersOf(owner).Armed.Any(armed => armed.TriggerId == trigger && armed.IsRunning),
            "the trigger unit owner arms the trigger");
        (await UnitKinds.WaitForHolderAsync(hosts, TriggerHostOwnedUnit.Key)).Should().BeSameAs(owner, "no rebalance moved the kind");
        hosts.Where(services => services != owner).Sum(services => ClusterAcceptanceFactory.TriggersOf(services)
            .Armed.Count(armed => armed.TriggerId == trigger && armed.IsRunning)).Should().Be(0);

        AssertNoFence();
    }

    [Fact]
    public async Task A_workflow_deleted_on_A_is_gone_from_the_state_B_and_C_serve_and_their_coordinators_are_dropped()
    {
        var peers = await BeginAsync();
        await factory.SeedHouseholdMemberAsync();
        var workflow = await WorkflowAsync("Doomed");
        await factory.AwaitAppliedAsync();
        var engines = peers.Select(peer => peer.Services).Append(factory.Services)
            .Select(services => services.GetRequiredService<WorkflowEngine>()).ToArray();
        foreach (var engine in engines)
        {
            await engine.ExecuteAsync(workflow, fire: null, inputParameters: null);
        }

        engines.Select(engine => engine.CoordinatorCount).Should().NotBeEmpty().And.OnlyContain(count => count >= 1);
        var coordinators = engines.Select(engine => engine.CoordinatorCount).ToArray();
        foreach (var peer in peers)
        {
            PinnedRead.Read<WorkflowState, bool>(peer.Services, WorkflowReconciler.Type, state => state.Workflows.Contains(workflow))
                .Should().BeTrue();
        }

        var response = await WriteAsync(() => host.DeleteAsync($"api/workflows/{workflow}"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        foreach (var peer in peers)
        {
            PinnedRead.Read<WorkflowState, bool>(peer.Services, WorkflowReconciler.Type, state => state.Workflows.Contains(workflow))
                .Should().BeFalse("the peer serves the generation without the deleted workflow");
        }

        for (var i = 0; i < engines.Length; i++)
        {
            var (engine, expected) = (engines[i], coordinators[i] - 1);
            await Waits.UntilAsync(() => engine.CoordinatorCount == expected, $"host {i} forgets the deleted workflow's coordinator");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_delta_usage_meter_created_on_A_is_in_the_state_B_and_C_serve_and_their_index()
    {
        var peers = await BeginAsync();
        await factory.SeedHouseholdMemberAsync();
        await AdministratorAsync("utility");
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Sensor", "Meter source", null, plugin, "ext-1");
        await factory.AwaitAppliedAsync();

        var response = await WriteAsync(() => host.PostAsJsonAsync("api/utility/meters", new CreateUtilityMeterRequest(
            "Mains DeltaUsage", "Electricity", device, "power", "kWh", "DeltaUsage", null, null, true, null)));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        foreach (var peer in peers)
        {
            PinnedRead.Read<UtilityMeterState, bool>(
                peer.Services, UtilityMeterReconciler.Type, state => state.Series.Contains((device, "power")))
                .Should().BeTrue("the peer serves the generation that holds the meter");
        }

        foreach (var peer in peers)
        {
            var index = peer.Services.GetRequiredService<DeltaUsageMeterIndex>();
            await Waits.UntilAsync(() => index.Series.Contains((device, "power")), "the peer installs the meter in its ingest index");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task An_egress_entry_added_on_A_is_in_the_allowlist_B_and_C_serve_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("egress");
        const string pattern = "accept-egress.example";
        bool Allowed(IServiceProvider peer) => PinnedRead.Read<EgressAllowlistSnapshot, bool>(
            peer, EgressReconciler.Type, state => state.AllowedHostPatterns.Any(entry => entry.MatchesHost(pattern)));
        foreach (var peer in peers)
        {
            Allowed(peer.Services).Should().BeFalse();
        }

        var response = await WriteAsync(() => host.PostAsJsonAsync("api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", pattern, null)])));

        response.EnsureSuccessStatusCode();
        foreach (var peer in peers)
        {
            Allowed(peer.Services).Should().BeTrue("the peer serves the generation that holds the entry");
        }

        foreach (var peer in peers)
        {
            var provider = peer.Services.GetRequiredService<IEgressAllowlistProvider>();
            await Waits.UntilAsync(
                () => provider.Current.AllowedHostPatterns.Any(entry => entry.MatchesHost(pattern)), "the peer installs the allowlist");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_key_trusted_and_then_revoked_on_A_is_seen_by_B_and_C_on_their_next_read()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("trusted-keys");
        var key = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());
        async Task<Reeve.Application.Plugins.TrustedKeysConfig> ReadAsync(IServiceProvider peer) =>
            await peer.GetRequiredService<Reeve.Application.Plugins.ITrustedKeysSource>().ReadAsync();

        var trusted = await WriteAsync(() => host.PostAsJsonAsync("api/plugins/trusted-keys",
            new Reeve.Contracts.TrustSigningKeyRequest(key, "reeve", null)));

        var entry = await trusted.Content.ReadFromJsonAsync<Reeve.Contracts.TrustedSigningKeyDto>();
        foreach (var peer in peers)
        {
            (await ReadAsync(peer.Services)).Trusted.Should().Contain(k => k.PublicKeyMlDsa65 == key, "the peer reads the trust on its next read");
        }

        await WriteAsync(() => host.DeleteAsync($"api/plugins/trusted-keys/{entry!.Id}"));

        foreach (var peer in peers)
        {
            var seen = await ReadAsync(peer.Services);
            seen.Trusted.Should().NotContain(k => k.PublicKeyMlDsa65 == key, "the peer no longer offers the revoked key");
            seen.Revoked.Should().Contain(key, "the peer reads the revocation on its next read");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task An_oidc_provider_switching_idp_roles_on_A_changes_the_gate_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("oidc");
        var provider = Guid.NewGuid();
        (await host.PutAsJsonAsync("api/integrations/oidc", SettingsReconcilerReplicaTests.OidcRequest(provider, useIdpRoles: false)))
            .EnsureSuccessStatusCode();
        await factory.AwaitAppliedAsync();
        foreach (var peer in peers)
        {
            SettingsReconcilerReplicaTests.RulesOutOn(peer, provider).Should().BeTrue("the provider takes no roles from the IdP");
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            "api/integrations/oidc", SettingsReconcilerReplicaTests.OidcRequest(provider, useIdpRoles: true)));

        response.EnsureSuccessStatusCode();
        foreach (var peer in peers)
        {
            SettingsReconcilerReplicaTests.RulesOutOn(peer, provider).Should().BeFalse("the acknowledged write made the provider sync roles");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_media_plane_switch_flipped_on_A_is_declared_on_B_and_C_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("media-plane");
        StoredMediaPlaneSwitches Declared(IServiceProvider peer) =>
            PinnedRead.Read<StoredMediaPlaneSwitches, StoredMediaPlaneSwitches>(peer, MediaPlaneReconciler.Type, state => state);
        foreach (var peer in peers)
        {
            Declared(peer.Services).Should().Be(new StoredMediaPlaneSwitches(true, true, true), "no row reads all on");
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            "api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)));

        response.EnsureSuccessStatusCode();
        foreach (var peer in peers)
        {
            Declared(peer.Services).Should().Be(new StoredMediaPlaneSwitches(false, true, false, false));
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_workload_settings_save_on_A_is_the_build_B_and_C_serve_and_the_view_they_answer()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("workload-settings");
        long Version(IServiceProvider peer) =>
            PinnedRead.Read<WorkloadSettingsState, long>(peer, WorkloadSettingsReconciler.Type, state => state.Version);
        var before = peers.Select(peer => Version(peer.Services)).ToArray();
        foreach (var peer in peers)
        {
            (await WorkloadGatewayResourceApiTests.SettingsPausedAsync(peer.Client)).Should().BeFalse();
        }

        var response = await WriteAsync(() => host.PutAsync("api/integrations/workload-orchestrator/reconciliation-paused", new StringContent(
            """{"paused":true}""", Encoding.UTF8, "application/json")));

        response.EnsureSuccessStatusCode();
        for (var i = 0; i < peers.Count; i++)
        {
            Version(peers[i].Services).Should().BeGreaterThan(before[i], "the peer serves the generation built after the save");
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        foreach (var peer in peers)
        {
            var left = deadline - DateTimeOffset.UtcNow;
            (await WorkloadGatewayResourceApiTests.WaitForSettingsPausedAsync(peer.Client, true, left > TimeSpan.Zero ? left : TimeSpan.Zero))
                .Should().BeTrue("the peer drops its cached settings view well inside the library's own 15 s cache expiry");
        }

        AssertNoFence();
    }

    [Fact]
    public async Task A_device_exposure_set_on_A_is_in_the_bridge_state_B_and_C_serve_when_acknowledged()
    {
        var peers = await BeginAsync();
        await AdministratorAsync("matter-bridge");
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var lamp = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, plugin, "ext-1");
        await factory.AwaitAppliedAsync();
        bool Exposed(IServiceProvider peer) => PinnedRead.Read<MatterBridgeState, bool>(
            peer, MatterBridgeReconciler.Type, state => state.ExposedDevices.ContainsKey(lamp));
        foreach (var peer in peers)
        {
            Exposed(peer.Services).Should().BeFalse();
        }

        var response = await WriteAsync(() => host.PutAsJsonAsync(
            $"api/integrations/matter-bridge/devices/{lamp}", new UpdateMatterBridgeDeviceExposureRequest(true)));

        response.EnsureSuccessStatusCode();
        foreach (var peer in peers)
        {
            Exposed(peer.Services).Should().BeTrue("the peer serves the generation that holds the exposure");
        }

        AssertNoFence();
    }

    private async Task<IReadOnlyList<FencedReplica>> BeginAsync(bool reset = true)
    {
        if (reset)
        {
            await factory.ResetDatabaseAsync();
        }

        var (b, c) = await factory.PeersAsync();
        factory.AssertStillServing();
        return [b, c];
    }

    private void AssertNoFence() => factory.AssertStillServing();

    private async Task<HttpResponseMessage> WriteAsync(Func<Task<HttpResponseMessage>> write)
    {
        var clock = Stopwatch.StartNew();
        var response = await write();
        clock.Stop();
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        response.StatusCode.Should().NotBe(HttpStatusCode.Accepted, "an unconfirmed write is not an acknowledged one");
        response.Headers.Select(header => header.Key).Should().NotContain(
            name => name.EndsWith("Skipped", StringComparison.OrdinalIgnoreCase), "no skip is open");
        clock.Elapsed.Should().BeLessThan(factory.AckTimeout);
        return response;
    }

    private async Task<Guid> AdministratorAsync(string name)
    {
        var admin = await factory.CreateUserAsync($"{name}-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        AcceptanceIdentity.Set(admin);
        return admin;
    }

    private async Task<Guid> WorkflowAsync(string name)
    {
        var created = await host.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest(name, null, SeededWorkflow.StartOnly, null, null));
        return (await created.Content.ReadCreatedWorkflowAsync()).Id;
    }

    private async Task<Guid> RunningInstanceAsync(IReadOnlyList<FencedReplica> peers)
    {
        var instance = await factory.CreatePluginInstanceAsync(VirtualDevices, "Settings instance");
        await factory.PublishPluginInstanceAsync(instance);
        foreach (var running in peers.Select(peer => peer.Services).Append(factory.Services))
        {
            await Waits.UntilAsync(() => Manager(running).IsInstanceRunning(instance), "the host starts the created instance");
        }

        return instance;
    }

    private static IPluginInstanceManager Manager(IServiceProvider services) => services.GetRequiredService<IPluginInstanceManager>();

    private static bool HoldsHttpOutbound(IServiceProvider services, Guid instance) =>
        ((IRunningPluginGrants)services.GetRequiredService<PluginInstanceManager>()).RunningGrants()
            .Where(grant => grant.InstanceId == instance)
            .SelectMany(grant => grant.Grant.Effective.Codes)
            .Contains(PluginPermissions.HttpOutbound);

    private static string? NameOf(IServiceProvider services, Guid device) =>
        PinnedRead.Read<DeviceState, string?>(services, DeviceReconciler.Type, state => state.NameOf(device));

    private static HelperReconcilerReplicaTests.RecordingHelperQueue RecorderOf(FencedReplica peer) =>
        (HelperReconcilerReplicaTests.RecordingHelperQueue)peer.Services.GetRequiredService<IHelperEvaluationQueue>();
}
