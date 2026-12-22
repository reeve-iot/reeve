using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class DeviceSteps
{
    public static IServiceCollection AddDeviceSteps(this IServiceCollection services, IConfiguration configuration) => services;
}
