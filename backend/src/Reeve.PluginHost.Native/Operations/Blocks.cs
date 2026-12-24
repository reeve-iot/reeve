using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Household;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using Reeve.PluginNative;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;
using BlockExecuteRequest = Reeve.PluginNative.BlockExecuteRequest;

namespace Reeve.PluginHost.Native;

internal sealed class BlockOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.BlockExecute);
        operations.Handle(NativeOperations.BlockSecret, async (host, request, token) =>
            new BlockSecretResponse(await host.Run!.Secrets.RevealAsync(request.Input, request.Value, token).ConfigureAwait(false)));
    }

    public override IEnumerable<object> Registrations(NativeType type) => [new NativeBlockRegistration(type)];
}

internal sealed class NativeBlockRegistration(NativeType type) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        type.Declared.Parts.Blocks.Select(block => new NativeBlockFactory(type, block)).ToArray();
}

internal sealed class NativeBlockFactory(NativeType type, BlockTypeDescriptor declared) : IWorkflowBlockFactory
{
    public string BlockTypeId => declared.BlockTypeId;

    public string DisplayName => declared.DisplayName;

    public string Description => declared.Description;

    public string Category => declared.Category;

    public IReadOnlyCollection<BlockPortDefinition> Inputs { get; } = declared.Inputs.Select(PortOf).ToArray();

    public IReadOnlyCollection<BlockPortDefinition> Outputs { get; } = declared.Outputs.Select(PortOf).ToArray();

    public IWorkflowBlockPlugin Create() => new NativeBlock(type, BlockTypeId);

    private static BlockPortDefinition PortOf(BlockPortDescriptor port) =>
        new(port.Name, port.DisplayName, PortValueType.OfDeclaration(port.Type), port.IsRequired, port.AllowedValues);
}

internal sealed class NativeBlock(NativeType type, string blockTypeId) : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var sent = ((PoolBlockHostServices)context.HostServices!).Request;
        var values = inputs.ToDictionary(input => input.Key, input => JsonSerializer.SerializeToElement(input.Value, BlockValueJson.Default.Object));
        var request = new BlockExecuteRequest(blockTypeId, values, context.ExecutionId, context.UserId, context.DeclaredOutputs, sent.HostTime)
        {
            NodeId = context.NodeId,
            InputTypes = sent.InputTypes,
        };
        var answer = await type.AskAsync(NativeOperations.BlockExecute, request, context, cancellationToken, NativeBlockFailures.Of).ConfigureAwait(false);
        return answer.Outputs.ToDictionary(output => output.Key, output => (object?)output.Value);
    }
}

internal static class NativeBlockFailures
{
    public static Exception Of(NativeError error)
    {
        var details = NativeFailures.Details<BlockFailureDetails>(error);
        if (details is null or { Kind: BlockFailureKind.Other, ExceptionType: null, Output: null })
        {
            return NativeFailures.ToException(error);
        }

        var data = new Dictionary<string, string> { [BlockFaults.ExceptionTypeKey] = details.ExceptionType ?? error.Code };
        if (details.Output is { } output)
        {
            data[BlockFaults.OutputKey] = output;
            return new PoolCallException(BlockFaults.OutputNotCarried, error.Message, data);
        }

        if (details is { Kind: BlockFailureKind.Coded, WorkflowCode: { } code } && !string.IsNullOrWhiteSpace(code))
        {
            data[BlockFaults.WorkflowCodeKey] = code;
        }

        data[BlockFaults.KindKey] = details.Kind switch
        {
            BlockFailureKind.Coded when data.ContainsKey(BlockFaults.WorkflowCodeKey) => BlockFaults.KindCoded,
            BlockFailureKind.Http => BlockFaults.KindHttp,
            BlockFailureKind.TaskCancelled => BlockFaults.KindTaskCancelled,
            _ => BlockFaults.KindOther,
        };
        return new PoolCallException(BlockFaults.Failed, error.Message, data);
    }
}

[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(DeviceRef))]
[JsonSerializable(typeof(RoomRef))]
[JsonSerializable(typeof(List<object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
internal sealed partial class BlockValueJson : JsonSerializerContext;
