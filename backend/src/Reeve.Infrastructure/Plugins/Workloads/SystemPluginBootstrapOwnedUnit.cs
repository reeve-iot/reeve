using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Plugins.Workloads;

public sealed class SystemPluginBootstrapOwnedUnit(
    PluginRegistry pluginRegistry,
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILogger<SystemPluginBootstrapOwnedUnit> logger) : IOwnedJob
{
    public const string Key = "system-plugin-bootstrap";

    private const string InstanceIdNamespace = "reeve-system-plugin:";

    public Task RunAsync(OwnedContext context, CancellationToken stop) => EnsureSystemPluginsAsync(stop);

    public async Task EnsureSystemPluginsAsync(CancellationToken cancellationToken)
    {
        var systemFactories = pluginRegistry.GetAll().Where(f => f.IsSystem).ToList();
        if (systemFactories.Count == 0)
        {
            return;
        }

        var provider = await ResolveConfiguredWorkloadProviderAsync(cancellationToken).ConfigureAwait(false);

        var failures = new List<Exception>();
        foreach (var factory in systemFactories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await EnsureSystemPluginAsync(factory, provider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == "invalid_manifest")
            {
                logger.LogError(ex,
                    "System-plugin boot hook: system plugin '{ModuleId}' ships an invalid deployment manifest; skipping it.",
                    factory.PluginTypeId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "System-plugin boot hook: failed to ensure system plugin '{ModuleId}'; the others still boot and the pass runs again.",
                    factory.PluginTypeId);
                failures.Add(ex);
            }
        }

        if (failures.Count > 0)
            throw new AggregateException("System-plugin boot hook: some system plugins could not be ensured.", failures);
    }

    private async Task EnsureSystemPluginAsync(IPluginFactory factory, WorkloadProviderId provider, CancellationToken cancellationToken)
    {
        var pluginTypeId = factory.PluginTypeId;

        var manifest = BundledDeploymentManifestReader.Parse(factory.DeploymentManifestJson, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered);
        if (manifest is null)
        {
            logger.LogWarning(
                "System-plugin boot hook: factory '{ModuleId}' is flagged IsSystem but declares no deployment manifest; "
                + "skipping (a system plugin must contribute workloads via DeploymentManifestJson).",
                pluginTypeId);
            return;
        }

        var now = clock.UtcNow;

        var profile = PluginRepositoryService.DeriveConsentedDeploymentProfile(
            manifest, operatorParameters: null, DescribeProvider(provider));

        bool created;
        Guid instanceId;
        bool instanceEnabled;

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var consentStore = scope.ServiceProvider
                .GetRequiredService<Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore>();

            var grant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
                await db.PluginGrants
                    .Where(g => g.RepositoryId == PluginGrant.BundledRepositoryId)
                    .ToListAsync(cancellationToken).ConfigureAwait(false),
                PluginGrant.BundledRepositoryId, pluginTypeId);
            if (grant is null)
            {
                grant = new PluginGrant(
                    PluginGrant.BundledRepositoryId,
                    pluginTypeId,
                    factory.RequestedPermissions,
                    factory.RequestedDeviceTypes,
                    factory.RequestedHosts,
                    now);
                db.PluginGrants.Add(grant);
            }

            if (!Reeve.Domain.Entities.DeploymentGrantPrecedence.PermitsDeployment(grant))
            {
                logger.LogWarning(
                    "System-plugin boot hook: '{ModuleId}' holds no '{DeployCode}' permission, so its workloads are "
                    + "not materialized; recording an owner-implicit profile here would be read by nobody.",
                    pluginTypeId, Reeve.Domain.Entities.DeploymentGrantPrecedence.DeployCode);
            }
            else if (await consentStore.GetProfileAsync(
                grant.RepositoryId, grant.PluginTypeId, cancellationToken).ConfigureAwait(false) is null)
            {
                await consentStore.SetProfileAsync(
                    grant.RepositoryId, grant.PluginTypeId, profile, now, cancellationToken).ConfigureAwait(false);
            }

            var existing = await db.PluginInstances
                .FirstOrDefaultAsync(i => i.PluginTypeId == pluginTypeId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                instanceId = DeterministicInstanceId(pluginTypeId);
                var instance = new PluginInstance(instanceId, pluginTypeId, factory.DisplayName, isEnabled: true, now);
                db.PluginInstances.Add(instance);
                created = true;
                instanceEnabled = true;
                logger.LogInformation(
                    "System-plugin boot hook: auto-creating + enabling system plugin '{ModuleId}' (owner-implicit consent).",
                    pluginTypeId);
            }
            else
            {
                instanceId = existing.Id;
                created = false;
                instanceEnabled = existing.IsEnabled;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!created && !instanceEnabled)
        {
            logger.LogInformation(
                "System-plugin boot hook: system plugin '{ModuleId}' is operator-disabled; leaving it disabled (not re-enabling).",
                pluginTypeId);
            return;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var scope = scopeFactory.CreateScope();
            try
            {
                var enforcer = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer>();
                var materialized = await enforcer.MaterializeAsync(
                    instanceId, NoParameters, suppressReconcileNudge: false, cancellationToken).ConfigureAwait(false);
                if (materialized.Outcome == Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Held)
                {
                    logger.LogInformation(
                        "System-plugin boot hook: materialization of system plugin '{ModuleId}' is held ({Message}); the next run retries it.",
                        pluginTypeId, materialized.Message);
                    return;
                }

                if (materialized.Outcome is not (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Materialized
                    or Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.NotDeclared))
                {
                    logger.LogWarning(
                        "System-plugin boot hook: system plugin '{ModuleId}' was not materialized ({Outcome}): {Message}",
                        pluginTypeId, materialized.Outcome, materialized.Message);
                }

                return;
            }
            catch (WorkloadConcurrencyConflictException exception) when (attempt < 3)
            {
                logger.LogDebug(exception,
                    "System-plugin boot hook: materialization of '{ModuleId}' lost a workload row race; rereading before retry {Attempt}.",
                    pluginTypeId, attempt + 1);
            }
        }
    }

    private static readonly IReadOnlyDictionary<string, string?> NoParameters =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    private async Task<WorkloadProviderId> ResolveConfiguredWorkloadProviderAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var orchestratorSettings = scope.ServiceProvider.GetService<IWorkloadOrchestratorSettingsService>();
        if (orchestratorSettings is null)
        {
            return Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;
        }

        try
        {
            var settings = await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false);
            return settings.EffectiveProvider;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "System-plugin boot hook: workload-orchestrator settings read failed; defaulting the provider to "
                + "Kubernetes for consent derivation (the ⊆-gated security axis is provider-independent).");
            return Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;
        }
    }

    private WorkloadProviderDescriptor DescribeProvider(WorkloadProviderId provider)
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IWorkloadProviderRegistry>()?.Describe(provider)
               ?? Reeve.Infrastructure.Workloads.ShippedWorkloadProviders.Describe(provider);
    }

    internal static Guid DeterministicInstanceId(string pluginTypeId)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(InstanceIdNamespace + pluginTypeId));
        return new Guid(bytes);
    }
}
