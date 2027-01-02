using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Workflows.Reconciling;

public static class WorkflowsConfigGroup
{
    public static IServiceCollection AddWorkflowsConfigGroup(this IServiceCollection services) => services
        .AddPartedConfigSnapshot<ConfigurationRead, WorkflowDefinitionRows, WorkflowDefinitionState>(
            ConfigGroup.Workflows,
            WorkflowDefinitionStateLoader.Parts,
            read => read,
            _ => (rows, _) => WorkflowDefinitionState.Build(rows.Workflows, rows.Enabled));
}
