using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Workflows.Reconciling;

public static class WorkflowsConfigGroup
{
    public static IServiceCollection AddWorkflowsConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<(List<WorkflowRow> Workflows, List<WorkflowEnabledRow> Enabled), WorkflowDefinitionState>(
            ConfigGroup.Workflows,
            (read, ct) => WorkflowDefinitionStateLoader.LoadAsync(read.Workflows, read.Db, ct),
            (rows, _) => WorkflowDefinitionState.Build(rows.Workflows, rows.Enabled));
}
