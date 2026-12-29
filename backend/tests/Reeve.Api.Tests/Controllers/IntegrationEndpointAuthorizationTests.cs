using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class IntegrationEndpointAuthorizationTests
{
    private const string View = PermissionCodes.IntegrationsView;
    private const string Manage = PermissionCodes.IntegrationsManage;
    private const string Approve = PermissionCodes.WorkloadsApprove;

    public enum Gate
    {
        Viewer,
        Manager,
        Approver,
        ManagingApprover,
        DecidedByService,
    }

    private static readonly IReadOnlyList<string[]> Callers =
        [[], [View], [Manage], [Approve], [View, Approve], [Manage, Approve]];

    private static readonly IReadOnlyDictionary<Type, IReadOnlyDictionary<Gate, string[]>> Endpoints =
        new Dictionary<Type, IReadOnlyDictionary<Gate, string[]>>
        {
            [typeof(ApplicationsController)] = Gates(
                viewer: ["Types", "List", "Get"],
                manager: ["Preview", "PreviewUpdate", "SetEnabled", "Remove"],
                managingApprover: ["Deploy", "Update"]),
            [typeof(DiscoveryController)] = Gates(
                service: ["GetCandidates", "DismissCandidate", "TriggerScan"]),
            [typeof(IntegrationsController)] = Gates(
                viewer: ["GetMatterBridge", "GetMatterBridgeDevices", "GetMatterBridgeScenes"],
                manager:
                [
                    "UpdateMatterBridge", "GetMatterBridgeIdentity", "UpdateMatterBridgeIdentity",
                    "UpdateMatterBridgeDeviceExposure", "UpdateMatterBridgeDeviceName", "UpdateMatterBridgeDeviceOnOffKind",
                    "UpdateMatterBridgeSceneExposure", "ResyncMatterBridge", "OpenMatterBridgeCommissioning",
                    "RemoveMatterBridgeFabric", "RotateMatterBridgeCode",
                ],
                service: ["GetIntegrations", "UpdateOidc", "GetHealth", "TestNotification"]),
            [typeof(PluginActionFlowController)] = Gates(manager: ["Start"]),
            [typeof(PluginConfigFlowController)] = Gates(manager: ["Start", "Submit", "Abort"]),
            [typeof(PluginOptionsFlowController)] = Gates(manager: ["Start"]),
            [typeof(PluginOperationsController)] = Gates(viewer: ["List"]),
            [typeof(PluginPoolsController)] = Gates(
                viewer: ["List", "Details", "ListUnplaced"],
                manager:
                [
                    "Deploy", "Update", "Spread", "RotateToken", "Delete", "PreviewPoolsUpdate",
                    "SetDefault", "ClearDefault", "Assign",
                ],
                managingApprover: ["UpdatePools"]),
            [typeof(PluginsController)] = Gates(
                service:
                [
                    "GetPluginTypes", "GetInstances", "GetNavigation", "GetInstance", "CreateInstance", "UpdateInstance",
                    "GetInstanceRemovalNotice", "DeleteInstance", "UninstallType", "SetEnabled", "TriggerResync",
                    "GetReloadPreview", "ReloadInstance", "DownloadDiagnostics", "GetDiagnosticsView", "GetView",
                    "GetIframeAllowlist",
                ]),
            [typeof(PluginMarketplaceController)] = Gates(service: ["Search", "Detail"]),
            [typeof(PluginAutoUpdateController)] = Gates(service: ["Get", "Set", "Approve", "Reject"]),
            [typeof(PluginRepositoriesController)] = Gates(
                service: ["List", "Add", "Delete", "Sync", "Releases", "Install", "SetSigningKey"]),
            [typeof(PluginTrustedKeysController)] = Gates(service: ["List", "Trust", "Revoke"]),
            [typeof(PluginPermissionsController)] = Gates(service: ["Get", "Update"]),
            [typeof(RepositoryCredentialsController)] = Gates(manager: ["List", "Create", "Delete"]),
            [typeof(ResourceIndexesController)] = Gates(
                viewer: ["GetIndexes"],
                manager: ["AddIndex", "UpdateIndex", "DeleteIndex", "SyncIndex"]),
            [typeof(WorkloadAdoptionController)] = Gates(manager: ["Detect"], approver: ["Adopt"]),
            [typeof(WorkloadConsentRenewalController)] = Gates(manager: ["Get"], managingApprover: ["Renew"]),
            [typeof(WorkloadDeviceDiscoveryController)] = Gates(manager: ["Discover"]),
            [typeof(WorkloadForgetController)] = Gates(manager: ["GetAvailability", "Forget"]),
            [typeof(WorkloadInstallPreviewController)] = Gates(manager: ["Consent", "Preflight"]),
            [typeof(WorkloadNetworkAttachmentsController)] = Gates(manager: ["List"]),
            [typeof(WorkloadNodeInventoryController)] = Gates(manager: ["List"]),
            [typeof(WorkloadOrchestratorSettingsController)] = Gates(
                viewer: ["Get", "GatewayStatus"],
                manager: ["GetGateway"],
                approver: ["SaveProvider", "SaveSelection", "SetReconciliationPaused", "Test"]),
            [typeof(WorkloadOrphansController)] = Gates(manager: ["List"], approver: ["Purge"]),
            [typeof(WorkloadRelocateController)] = Gates(approver: ["Plan", "Execute"]),
            [typeof(WorkloadRetainedVolumesController)] = Gates(
                viewer: ["List"],
                manager: ["Reattach"],
                managingApprover: ["Purge"]),
            [typeof(WorkloadUpdatesController)] = Gates(
                viewer: ["Status", "Intent", "Parked"],
                manager: ["Preview"],
                managingApprover: ["Abandon"]),
            [typeof(WorkloadsController)] = Gates(
                viewer: ["List", "Get", "GetVolumes", "GetResources"],
                manager:
                [
                    "GetPendingReferenceRollouts", "GetLogs", "ResizeVolume", "SetResources", "Restart", "Redeploy", "Scan",
                    "Pause", "Resume", "SetObserveOnly", "UpdateParameters", "ApproveCurrentSecretReferences", "RotateToken",
                    "SwitchToManual", "GetArtifacts", "RevealArtifacts", "GetSessionDiagnostics",
                ]),
        };

    [Fact]
    public async Task Every_endpoint_about_integrations_admits_exactly_the_callers_of_its_gate()
    {
        await using var services = Services();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var policies = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var wrong = new List<string>();

        foreach (var (controller, gates) in Endpoints)
        {
            foreach (var (gate, names) in gates)
            {
                foreach (var name in names)
                {
                    var action = Actions(controller).Single(candidate => candidate.Name == name);
                    var policy = (await AuthorizationPolicy.CombineAsync(policies, Requirements(controller, action)))!;
                    foreach (var held in Callers)
                    {
                        var admitted = (await authorization.AuthorizeAsync(Caller(held), policy)).Succeeded;
                        if (admitted != Admits(gate, held))
                        {
                            wrong.Add($"{controller.Name}.{name} {(admitted ? "admits" : "refuses")} [{string.Join(", ", held)}]");
                        }
                    }
                }
            }
        }

        wrong.Should().BeEmpty();
    }

    [Fact]
    public void Every_action_of_a_listed_controller_has_a_gate()
    {
        var listed = Endpoints.SelectMany(controller => controller.Value.Values.SelectMany(names => names)
            .Select(name => $"{controller.Key.Name}.{name}"));
        var declared = Endpoints.Keys.SelectMany(controller => Actions(controller)
            .Select(action => $"{controller.Name}.{action.Name}"));

        listed.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void Every_controller_gated_by_an_integrations_code_is_listed()
    {
        string[] codes = [View, Manage];

        var gated = typeof(PluginsController).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type))
            .Where(type => Actions(type).Any(action => Requirements(type, action).Any(data => codes.Contains(data.Policy))));

        gated.Should().BeSubsetOf(Endpoints.Keys);
    }

    private static bool Admits(Gate gate, string[] held) => gate switch
    {
        Gate.Viewer => held.Contains(View) || held.Contains(Manage),
        Gate.Manager => held.Contains(Manage),
        Gate.Approver => held.Contains(Approve),
        Gate.ManagingApprover => held.Contains(Manage) && held.Contains(Approve),
        Gate.DecidedByService => true,
        _ => throw new ArgumentOutOfRangeException(nameof(gate), gate, null),
    };

    private static IReadOnlyDictionary<Gate, string[]> Gates(
        string[]? viewer = null,
        string[]? manager = null,
        string[]? approver = null,
        string[]? managingApprover = null,
        string[]? service = null) =>
        new Dictionary<Gate, string[]>
        {
            [Gate.Viewer] = viewer ?? [],
            [Gate.Manager] = manager ?? [],
            [Gate.Approver] = approver ?? [],
            [Gate.ManagingApprover] = managingApprover ?? [],
            [Gate.DecidedByService] = service ?? [],
        };

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>().Any());

    private static IEnumerable<IAuthorizeData> Requirements(Type controller, MethodInfo action) =>
        controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true));

    private static ClaimsPrincipal Caller(string[] held) => new(new ClaimsIdentity(
        held.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code))
            .Append(new Claim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType)),
        "test"));

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(ReeveAuthorizationPolicies.Add);
        return services.BuildServiceProvider();
    }
}
