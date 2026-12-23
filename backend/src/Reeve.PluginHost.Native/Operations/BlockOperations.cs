using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Household;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;
using BlockExecuteRequest = Reeve.PluginNative.BlockExecuteRequest;
using BlockExecuteResponse = Reeve.PluginNative.BlockExecuteResponse;

namespace Reeve.PluginHost.Native.Operations;

internal static class BlockOperations
{
    public static void Register(NativeHostOperations operations) =>
        operations.Handle(NativeOperations.BlockSecret, RevealAsync, DetailsOf);

    private static async Task<BlockSecretResponse> RevealAsync(NativeHost host, BlockSecretRequest request)
    {
        var run = (NativeBlockRun)host;
        return new BlockSecretResponse(await run.Context.Secrets.RevealAsync(request.Input, request.Value, run.Cancellation).ConfigureAwait(false));
    }

    private static JsonElement DetailsOf(Exception exception)
    {
        var code = (exception as IWorkflowCodedException)?.Code;
        var details = new BlockFailureDetails
        {
            Kind = code is null ? BlockFailureKind.Other : BlockFailureKind.Coded,
            WorkflowCode = code,
            ExceptionType = exception.GetType().Name,
        };
        return JsonSerializer.SerializeToElement(details, NativeJson.Info<BlockFailureDetails>());
    }
}

internal sealed class NativeBlockRun(WorkflowBlockContext context, CancellationToken cancellation) : NativeHost(NativeScopes.Run, cancellation)
{
    private readonly ConcurrentDictionary<(string Code, string Message), Exception> failedCalls = new();

    public WorkflowBlockContext Context => context;

    public override void CallFailed(NativeError error, Exception exception) => failedCalls[(error.Code, error.Message)] = exception;

    public Exception? CauseOf(NativeError error) => failedCalls.GetValueOrDefault((error.Code, error.Message));
}

internal sealed class NativeBlockRegistration(PluginDeclaration declared, INativePlugin plugin) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        declared.Parts.Blocks.Select(block => new NativeBlockFactory(block, plugin)).ToList();
}

internal sealed class NativeBlockFactory(BlockTypeDescriptor block, INativePlugin plugin) : IWorkflowBlockFactory
{
    public string BlockTypeId => block.BlockTypeId;

    public string DisplayName => block.DisplayName;

    public string Description => block.Description;

    public string Category => block.Category;

    public IReadOnlyCollection<BlockPortDefinition> Inputs { get; } = block.Inputs.Select(PortOf).ToList();

    public IReadOnlyCollection<BlockPortDefinition> Outputs { get; } = block.Outputs.Select(PortOf).ToList();

    public IWorkflowBlockPlugin Create() => new NativeBlock(block.BlockTypeId, plugin);

    private static BlockPortDefinition PortOf(BlockPortDescriptor port) =>
        new(port.Name, port.DisplayName, PortValueType.OfDeclaration(port.Type), port.IsRequired, port.AllowedValues);
}

internal sealed class NativeBlock(string blockTypeId, INativePlugin plugin) : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var run = new NativeBlockRun(context, cancellationToken);
        try
        {
            return OutputsOf(await plugin.AskAsync(NativeOperations.BlockExecute.Name, run, RequestOf(inputs, context)).ConfigureAwait(false));
        }
        catch (NativeFailureException failure)
        {
            throw run.CauseOf(failure.Error) ?? NativeBlockFailures.Of(failure.Error);
        }
    }

    private string RequestOf(IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context) =>
        NativeJson.Write(new BlockExecuteRequest(
            blockTypeId,
            inputs.ToDictionary(input => input.Key, input => JsonSerializer.SerializeToElement(input.Value, BlockValueJson.Default.Object)),
            context.ExecutionId,
            context.UserId,
            context.DeclaredOutputs,
            HostTimeOf(context))
        {
            NodeId = context.NodeId,
        });

    private static DateTimeOffset HostTimeOf(WorkflowBlockContext context) =>
        (context.HostServices?.TryGet<IScriptHostServices>()?.Time ?? TimeProvider.System).GetUtcNow();

    private static Dictionary<string, object?> OutputsOf(string? answer)
    {
        if (answer is null)
        {
            throw new InvalidOperationException("The block answered no outputs.");
        }

        try
        {
            return NativeJson.Read<BlockExecuteResponse>(answer).Outputs.ToDictionary(output => output.Key, output => (object?)output.Value);
        }
        catch (JsonException exception)
        {
            throw new JsonException($"The answer of the block cannot be read: {exception.Message}", exception);
        }
    }
}

internal static class NativeBlockFailures
{
    public static Exception Of(NativeError error)
    {
        var details = DetailsOf(error);
        var data = new Dictionary<string, string> { [BlockFaults.ExceptionTypeKey] = details.ExceptionType ?? error.Code };
        if (details.Output is { } output)
        {
            data[BlockFaults.OutputKey] = output;
            return new PoolCallException(BlockFaults.OutputNotCarried, error.Message, data);
        }

        data[BlockFaults.KindKey] = KindOf(details);
        if (data[BlockFaults.KindKey] == BlockFaults.KindCoded)
        {
            data[BlockFaults.WorkflowCodeKey] = details.WorkflowCode!;
        }

        return new PoolCallException(BlockFaults.Failed, error.Message, data);
    }

    private static string KindOf(BlockFailureDetails details) => details.Kind switch
    {
        BlockFailureKind.Coded when !string.IsNullOrWhiteSpace(details.WorkflowCode) => BlockFaults.KindCoded,
        BlockFailureKind.Http => BlockFaults.KindHttp,
        BlockFailureKind.TaskCancelled => BlockFaults.KindTaskCancelled,
        _ => BlockFaults.KindOther,
    };

    private static BlockFailureDetails DetailsOf(NativeError error)
    {
        try
        {
            return error.Details?.Deserialize(NativeJson.Info<BlockFailureDetails>()) ?? new BlockFailureDetails();
        }
        catch (JsonException exception)
        {
            throw new JsonException($"The details of the block's failure '{error.Message}' cannot be read: {exception.Message}", exception);
        }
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
