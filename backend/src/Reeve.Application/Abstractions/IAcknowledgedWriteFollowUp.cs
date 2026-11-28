namespace Reeve.Application.Abstractions;

public interface IAcknowledgedWriteFollowUp
{
    Task AfterAcknowledgementAsync(Func<Task> followUp);
}
