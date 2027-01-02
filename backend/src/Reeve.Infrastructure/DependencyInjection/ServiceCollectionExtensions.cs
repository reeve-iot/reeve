using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Workflows.Debugging;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Infrastructure.Workflows.Waking;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment)
    {
        RegisterHostRuntime(services, configuration);
        RegisterAlertDelivery(services, configuration);
        RegisterPoolAlertFacts(services);
        RegisterDeviceIngestViews(services);
        RegisterConfigurationSnapshots(services);
        services.AddBusinessEvents();
        RegisterAlertSources(services);
        RegisterSecretProviders(services, configuration);
        RegisterKnownSecrets(services, configuration);
        RegisterCredentialProtection(services);
        RegisterSessions(services, configuration);
        services.AddOidcSessionRefresh();
        RegisterOidcSettings(services);
        RegisterReplicaRequests(services);
        services.AddAutomationFires();
        services.AddTriggerMatching();
        RegisterWorkloadHostBoot(services);
        RegisterPostgresOptions(services, configuration);
        RegisterSignInOptions(services, configuration);
        RegisterDemoOptions(services, configuration);
        RegisterRetentionOptions(services, configuration);
        RegisterDeviceIngest(services, configuration);
        RegisterLoginLockout(services, configuration);
        RegisterOnboardingOptions(services, configuration);

        RefuseMissingStartupSettings(configuration);
        var boundConnectionString = RegisterPrimaryDatabase(services, configuration);
        RegisterWorkflowEngine(services, configuration, boundConnectionString);
        services.AddWorkflowGrains();
        services.AddWorkflowRunGrain();
        services.AddWorkflowDebugging();
        services.AddWorkflowRunWaking();
        services.AddWorkflowStarts();
        RegisterReadDatabase(services, configuration, boundConnectionString);
        RegisterAuthentication(services, configuration);

        RegisterAuthorization(services);
        RegisterWorkflowOptions(services, configuration);
        services.AddNativePluginBoot(configuration);
        RegisterNativePlugins(services);
        RegisterDeviceFeeds(services);
        RegisterCameraMotion(services, configuration);
        RegisterPluginHolders(services);
        RegisterPluginHostServices(services, configuration);
        RegisterRepositoryAccess(services, configuration);
        RegisterPluginInstances(services);
        RegisterPluginPools(services, configuration);
        RegisterPluginOutages(services);
        RegisterMatterBridge(services);
        RegisterEgressGuard(services, configuration);
        RegisterOidcClient(services);
        RegisterGuardedHttpClients(services);
        RegisterDatabaseSeeding(services);
        RegisterPasswords(services);
        RegisterIntegrationSettings(services);
        RegisterObjectStorage(services);
        RegisterRuntimeSettings(services);
        RegisterLogin(services);
        RegisterPluginReleaseManifests(services);
        RegisterTlsOptions(services);

        RegisterApplications(services);
        var workloads = RegisterWorkloadEngine(services, configuration, boundConnectionString);
        RegisterWorkloadSettings(services, configuration);
        RegisterAdapterSessions(services);
        RegisterAdapterGateway(services);
        RegisterAdapterOutage(services);
        RegisterWorkloadConsent(services);
        RegisterWorkloadJobs(services, configuration);
        RegisterWorkloadUpdates(services);
        RegisterWorkloadHostPorts(services, workloads);

        RegisterSecondFactors(services, configuration);
        RegisterOneTimeValues(services);
        RegisterHousehold(services);
        RegisterAuditAndEgressLog(services);
        RegisterDashboards(services);
        RegisterMatterExposure(services);
        RegisterGeofences(services);
        services.AddBabyMonitor(configuration);
        RegisterPeopleAndPlaces(services);
        RegisterDeviceOnboarding(services);
        RegisterPushDevices(services);
        RegisterUtilities(services);
        RegisterDeviceModels(services, configuration);
        RegisterMediaPlane(services, configuration);
        RegisterCameraViewerSlots(services);
        RegisterDeviceServices(services);
        RegisterPluginManagement(services, configuration);
        RegisterSystemAlertBus(services);
        RegisterPluginOAuth(services, configuration);
        RegisterRealtimeFallbacks(services);
        RegisterAutomations(services);
        RegisterHosting(services, configuration);
        RegisterWorkflowDebugAndHistory(services, configuration);
        RegisterApplicationDefaults(services, configuration);
        RegisterBlueprints(services, configuration);
        RegisterWidgets(services, configuration);
        services.AddPluginsOptions(configuration);
        RegisterPluginRepositories(services, configuration);
        services.AddClusterBus();
        RegisterPluginInstall(services);
        RegisterPoolPlacements(services);

        RegisterAutomationPlugins(services);
        RegisterDiscovery(services, configuration);
        RegisterHelpers(services, configuration);
        RegisterMaintenanceSteps(services, configuration);

        return services;
    }
}
