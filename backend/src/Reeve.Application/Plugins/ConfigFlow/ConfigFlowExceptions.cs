namespace Reeve.Application.Plugins.ConfigFlow;

public sealed class ConfigFlowNotFoundException(string flowId)
    : Exception($"Config flow '{flowId}' not found. It may have expired or been aborted.")
{
    public string FlowId { get; } = flowId;
}

public sealed class ConfigFlowAccessDeniedException(string flowId)
    : Exception($"Config flow '{flowId}' not found.")
{
    public string FlowId { get; } = flowId;
}

public sealed class ConfigFlowCapExceededException(Guid userId, int cap)
    : Exception($"User '{userId}' has reached the maximum of {cap} concurrent config flows.")
{
    public Guid UserId { get; } = userId;
    public int Cap { get; } = cap;
}

public sealed class ConfigFlowNotSupportedException(string pluginTypeId)
    : Exception($"Plugin '{pluginTypeId}' no longer supports config flows.")
{
    public string PluginTypeId { get; } = pluginTypeId;
}

public sealed class ConfigFlowBackNotAllowedException : Exception
{
    public const string ErrorCode = "INVALID_STEP_NAVIGATION";

    public ConfigFlowBackNotAllowedException(string stepId)
        : base($"Step navigation is not permitted for step '{stepId}'.")
    {
        StepId = stepId;
    }

    public ConfigFlowBackNotAllowedException(string stepId, string message)
        : base(message)
    {
        StepId = stepId;
    }

    public string StepId { get; }
}
