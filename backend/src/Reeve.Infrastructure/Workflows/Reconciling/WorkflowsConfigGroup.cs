using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Workflows.Reconciling;

public static class WorkflowsConfigGroup
{
    public static IServiceCollection AddWorkflowsConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<List<Guid>, WorkflowState>(
            ConfigGroup.Workflows,
            (read, ct) => WorkflowStateLoader.LoadAsync(read.Workflows, ct),
            (rows, _) => WorkflowState.Build(rows))
        .AddConfigReaction<WorkflowState>(sp =>
        {
            var deletions = sp.GetRequiredService<WorkflowDeletionConvergence>();
            WorkflowState? handled = null;
            return async (state, _) =>
            {
                await deletions.RunAsync(state.GoneSince(handled)).ConfigureAwait(false);
                handled = state;
            };
        });
}
