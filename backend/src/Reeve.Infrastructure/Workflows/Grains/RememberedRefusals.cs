namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class RememberedRefusals(TimeProvider time)
{
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    private readonly ExpiringEntries<Guid, WorkflowStartAnswer.Refused> refusals = new(time);

    public void Remember(Guid executionId, WorkflowStartAnswer.Refused refusal) =>
        refusals.Set(executionId, refusal, Retention);

    public WorkflowStartAnswer.Refused? Find(Guid executionId) =>
        refusals.TryGet(executionId, out var refusal) ? refusal : null;
}
