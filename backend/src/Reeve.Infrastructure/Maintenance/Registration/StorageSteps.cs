using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class StorageSteps
{
    public static IServiceCollection AddStorageSteps(this IServiceCollection services, IConfiguration configuration) => services;
}
