using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.DependencyInjection;

public static class AuthorizationCacheServiceCollectionExtensions
{
    public static IServiceCollection AddAuthorizationCaches(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthorizationCacheOptions>()
            .Bind(configuration.GetSection(AuthorizationCacheOptions.SectionName))
            .ValidateAnnotations<AuthorizationCacheOptions, AuthorizationCacheOptionsAnnotationsValidator>(AuthorizationCacheOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton(new AuthorizationCacheClock(TimeProvider.System));
        services.AddSingleton<DeviceViewerSnapshotProvider>();
        services.AddSingleton<IDeviceViewerSnapshotProvider>(sp => sp.GetRequiredService<DeviceViewerSnapshotProvider>());
        services.AddSingleton<DeviceAccessChangeSource>();
        services.AddSingleton<IDeviceAccessChangeSource>(sp => sp.GetRequiredService<DeviceAccessChangeSource>());
        services.AddSingleton<IAdminPermissionRecheckNotifier, AdminPermissionRecheckNotifier>();
        services.AddScoped<DeviceAccessContextProvider>();
        return services;
    }
}
