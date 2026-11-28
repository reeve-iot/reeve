namespace Reeve.Application.Plugins.Validation;

public sealed class PluginPreflightException : Exception
{
    public PreflightValidationFailure Failure { get; }

    public Guid InstanceId { get; }

    public PluginPreflightException(Guid instanceId, PreflightValidationFailure failure)
        : base($"Plugin pre-flight failed for instance {instanceId} with code '{failure.Code}'.")
    {
        InstanceId = instanceId;
        Failure = failure;
    }
}
