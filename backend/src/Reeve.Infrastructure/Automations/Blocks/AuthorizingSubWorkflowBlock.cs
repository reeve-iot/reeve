using Microsoft.Extensions.DependencyInjection;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class AuthorizingSubWorkflowBlock : SubWorkflowBlock
{
    protected override async Task AuthorizeAsync(
        Guid workflowId, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await context.Services.GetRequiredService<IWorkflowService>()
            .GetWorkflowAsync(context.UserId, workflowId, cancellationToken);
    }
}

public sealed class AuthorizingSubWorkflowBlockFactory : SubWorkflowBlockFactory
{
    public override IWorkflowBlockPlugin Create() => new AuthorizingSubWorkflowBlock();
}
