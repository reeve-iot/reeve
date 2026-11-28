using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Api.Controllers;

internal static class DraftAnalysisAnswer
{
    public static async Task<T> AskAsync<T>(Func<Task<T>> ask, Guid? workflowId, CancellationToken cancellationToken)
    {
        try
        {
            return await ask();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fault) when (fault is not (WorkflowNotFoundException or CompilationFaultException))
        {
            throw new WorkflowCompilationUnansweredException(
                workflowId ?? Guid.Empty, Guid.Empty, "Whether the draft compiles could not be answered. Asking again may succeed.", fault);
        }
    }
}
