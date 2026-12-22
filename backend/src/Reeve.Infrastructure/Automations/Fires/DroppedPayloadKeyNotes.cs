using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Triggers;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations.Fires;

internal sealed class DroppedPayloadKeyNotes(
    IServiceScopeFactory scopeFactory,
    ISystemClock clock,
    ILogger<DroppedPayloadKeyNotes> logger)
{
    public Task NoteInStartedRunAsync(Guid executionLogId, Guid triggerId, string droppedKeys, CancellationToken cancellationToken) =>
        NoteAsync(executionLogId, triggerId, $"The trigger's payload reached this run without {droppedKeys}.", cancellationToken);

    public Task NoteInWokenRunAsync(Guid executionLogId, Guid triggerId, string droppedKeys, CancellationToken cancellationToken) =>
        NoteAsync(executionLogId, triggerId, $"The trigger's payload handed to this run's wait came without {droppedKeys}.", cancellationToken);

    private async Task NoteAsync(Guid executionLogId, Guid triggerId, string note, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var journal = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            journal.WorkflowExecutionLogEntries.Add(new WorkflowExecutionLogEntry(
                Guid.NewGuid(), executionLogId, nodeId: string.Empty, blockTypeId: string.Empty,
                LogEntryLevel.Warning, $"{note} {TriggerPayloadBounds.Rule}",
                dataJson: null, iterationIndex: null, callStackJson: null, clock.UtcNow));
            await journal.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The payload keys trigger {TriggerId} left out could not be noted in run {ExecutionLogId}.",
                triggerId, executionLogId);
        }
    }
}
