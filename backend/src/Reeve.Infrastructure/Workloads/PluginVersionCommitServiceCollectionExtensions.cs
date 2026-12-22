using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Pipeline;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads;

internal static class PluginVersionCommitServiceCollectionExtensions
{
    internal static IServiceCollection AddPluginVersionCommit(this IServiceCollection services)
    {
        services.AddSingleton<IStage<WorkloadUpdateStageContext>, PluginVersionCommitStage>();
        services.AddSingleton<IPluginRuntimeState>(sp => sp.GetRequiredService<PluginRuntimeRecords>());
        services.AddSingleton<IPluginBlockTypeIds, PluginBlockTypeIds>();
        services.AddHostedService<PluginBootFinish>();
        return services;
    }
}
