using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginExtensionGrantScope
{
    public static async Task<IPluginHostServices> BuildAsync(
        IServiceProvider services,
        string ownerPluginTypeId,
        PluginManifestPermissions requestedFallback,
        ILogger logger,
        Reeve.Cluster.IGeneration? builtOn,
        CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<ReeveDbContext>();
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(db, ownerPluginTypeId, requestedFallback, cancellationToken)
            .ConfigureAwait(false);

        return await BuildForIdentityAsync(
            services, ownerPluginTypeId, repositoryId, requested, logger, builtOn, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IPluginHostServices> BuildForIdentityAsync(
        IServiceProvider services,
        string ownerPluginTypeId,
        Guid repositoryId,
        PluginManifestPermissions requested,
        ILogger logger,
        Reeve.Cluster.IGeneration? builtOn,
        CancellationToken cancellationToken)
    {
        var hostServicesFactory = services.GetRequiredService<IPluginHostServicesFactory>();
        var systemUserResolver = services.GetRequiredService<IPluginSystemUserResolver>();

        var systemUserId = await systemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);

        return await hostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.SteadyState,
                InstanceId: DeriveInstanceId(ownerPluginTypeId),
                RepositoryId: repositoryId,
                PluginTypeId: ownerPluginTypeId,
                Requested: requested,
                SystemUserId: systemUserId,
                Logger: logger,
                DeviceEvents: null,
                IssueRegistry: null,
                BuiltOn: builtOn),
            cancellationToken).ConfigureAwait(false);
    }

    public static Guid DeriveInstanceId(string ownerPluginTypeId)
    {
        var bytes = Encoding.UTF8.GetBytes("reeve:plugin-extension-instance:" + ownerPluginTypeId);
        var hash = SHA256.HashData(bytes);
        return new Guid(hash.AsSpan(0, 16));
    }
}

internal sealed class PluginScopedActivationProvider(IPluginHostServices host, IServiceProvider root) : IServiceProvider
{
    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IPluginHostServices))
            return host;

        if (serviceType == typeof(ILoggerFactory))
            return root.GetService(typeof(ILoggerFactory));
        if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
            return root.GetService(serviceType);

        return null;
    }
}
