using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class DeviceTargetException(string code, string detail, Exception? inner = null)
    : InvalidOperationException(detail, inner), IWorkflowCodedException
{
    public string Code { get; } = code;
}
