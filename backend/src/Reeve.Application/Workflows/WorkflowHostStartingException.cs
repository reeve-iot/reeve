namespace Reeve.Application.Workflows;

public sealed class WorkflowHostStartingException(string message) : Exception(message)
{
    public const string ErrorCode = "workflow_host_starting";

    public const int RetryAfterSeconds = 1;
}
