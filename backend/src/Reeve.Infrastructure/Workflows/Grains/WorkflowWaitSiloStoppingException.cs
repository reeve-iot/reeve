using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Alias("reeve.workflow.WorkflowWaitSiloStoppingException")]
internal sealed class WorkflowWaitSiloStoppingException()
    : Exception("The silo that holds the wait is stopping.");
