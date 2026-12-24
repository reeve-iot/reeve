using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal static class BlockFailures
{
    public static PoolCallException? FaultOf(Exception exception)
    {
        if (exception is PoolCallException)
        {
            return null;
        }

        if (exception is IWorkflowCodedException coded && ReadCode(coded) is { } code)
        {
            return Failed(exception, BlockFaults.KindCoded, code);
        }

        return Failed(exception, exception is HttpRequestException ? BlockFaults.KindHttp : BlockFaults.KindOther, null);
    }

    public static PoolCallException TaskCancelled(TaskCanceledException exception) =>
        Failed(exception, BlockFaults.KindTaskCancelled, null);

    public static PoolCallException Unknown(string blockTypeId) =>
        new(BlockFaults.Unknown, $"The plugin type exports no workflow block '{blockTypeId}'.");

    public static PoolCallException OutputNotCarried(string output, object? value)
    {
        var type = value?.GetType();
        return new PoolCallException(
            BlockFaults.OutputNotCarried,
            $"The output '{output}' holds a value of type {type?.FullName} that cannot be carried as JSON.",
            new Dictionary<string, string>
            {
                [BlockFaults.OutputKey] = output,
                [BlockFaults.ExceptionTypeKey] = type?.Name ?? string.Empty,
            });
    }

    private static string? ReadCode(IWorkflowCodedException exception)
    {
        try
        {
            return string.IsNullOrWhiteSpace(exception.Code) ? null : exception.Code;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static PoolCallException Failed(Exception exception, string kind, string? workflowCode)
    {
        var data = new Dictionary<string, string>
        {
            [BlockFaults.KindKey] = kind,
            [BlockFaults.ExceptionTypeKey] = PluginFailureText.NameOf(exception),
        };
        if (workflowCode is not null)
        {
            data[BlockFaults.WorkflowCodeKey] = workflowCode;
        }

        return new PoolCallException(BlockFaults.Failed, PluginFailureText.MessageOf(exception), data);
    }
}
