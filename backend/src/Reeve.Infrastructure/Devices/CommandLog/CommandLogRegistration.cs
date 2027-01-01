using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Devices.CommandLog;

internal static class CommandLogRegistration
{
    public static IServiceCollection AddCommandLogWriter(this IServiceCollection services)
    {
        services.AddSingleton<ICommandLogStore, CommandLogStore>();
        services.AddSingleton<CommandLogWriter>();
        services.AddBackendSiloService<CommandLogWriter>();
        services.AddSingleton<IAfterSiloStop>(provider => provider.GetRequiredService<CommandLogWriter>());
        return services;
    }
}
