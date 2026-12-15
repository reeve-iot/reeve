using System.Text;
using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class BlockTargets
{
    public const string Execute = "plugin.block.execute";
}

public static class BlockHostTargets
{
    public const string RevealSecret = "host.block.secret.reveal";
}

public static class BlockFaults
{
    public const string Failed = "block_failed";
    public const string Unknown = "block_unknown";
    public const string OutputNotCarried = "block_output_not_carried";

    public const string KindKey = "kind";
    public const string WorkflowCodeKey = "workflowCode";
    public const string ExceptionTypeKey = "exceptionType";
    public const string OutputKey = "output";

    public const string KindCoded = "coded";
    public const string KindHttp = "http";
    public const string KindTaskCancelled = "task_cancelled";
    public const string KindOther = "other";
}

public sealed record BlockExecuteRequest(
    string BlockTypeId,
    IReadOnlyDictionary<string, JsonElement> Inputs,
    string? NodeId,
    Guid ExecutionId,
    Guid UserId,
    IReadOnlyList<string> DeclaredOutputs,
    Guid? RevealHandle,
    IReadOnlyDictionary<string, string>? InputTypes,
    DateTimeOffset HostTime)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("BlockTypeId = ").Append(BlockTypeId)
            .Append(", Inputs = [").Append(string.Join(", ", Inputs.Keys)).Append(']')
            .Append(", NodeId = ").Append(NodeId)
            .Append(", ExecutionId = ").Append(ExecutionId)
            .Append(", UserId = ").Append(UserId)
            .Append(", DeclaredOutputs = [").Append(string.Join(", ", DeclaredOutputs)).Append(']')
            .Append(", RevealHandle = ").Append(RevealHandle is null ? "null" : "***")
            .Append(", InputTypes = [").Append(string.Join(", ", (InputTypes ?? new Dictionary<string, string>()).Select(type => $"{type.Key}: {type.Value}"))).Append(']')
            .Append(", HostTime = ").Append(HostTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}

public sealed record BlockExecuteResponse(IReadOnlyDictionary<string, JsonElement> Outputs)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Outputs = [").Append(string.Join(", ", Outputs.Keys)).Append(']');
        return true;
    }
}

public sealed record BlockSecretRevealRequest(Guid SubjectId, Guid RevealHandle, string Input)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId).Append(", RevealHandle = ***, Input = ").Append(Input);
        return true;
    }
}

public sealed record BlockSecretRevealResponse(IReadOnlyDictionary<string, string>? Values)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Values = ").Append(Values is null ? "null" : "[" + string.Join(", ", Values.Keys) + "]");
        return true;
    }
}
