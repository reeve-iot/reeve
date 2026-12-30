using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer")]
public abstract record WorkflowStartAnswer
{
    private protected WorkflowStartAnswer()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.Started")]
    public sealed record Started : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.Queued")]
    public sealed record Queued : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.RestartPending")]
    public sealed record RestartPending : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.Refused")]
    public sealed record Refused(
        [property: Id(0)] string Outcome,
        [property: Id(1)] string Reason) : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.Cancelled")]
    public sealed record Cancelled : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.Missing")]
    public sealed record Missing : WorkflowStartAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowStartAnswer.NotStored")]
    public sealed record NotStored : WorkflowStartAnswer;
}
