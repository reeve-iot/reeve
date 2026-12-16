using System.Text.Json;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledWorkflowBlockPlugin(PooledPartsOwner owner, string blockTypeId, IReadOnlySet<string> sensitiveInputs) : IWorkflowBlockPlugin
{
    private const string DynamicOutputPortsKey = "OutputPorts";

    public IReadOnlySet<string>? DynamicPortOutputs { get; init; }

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        if (context.HostServices is not PooledBlockHostServices host
            || !string.Equals(host.Owner.PluginTypeId, owner.PluginTypeId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The pooled block '{blockTypeId}' executes only through the sandbox that the host builds for it.");
        }

        RefuseInputsNamedAsOutputs(inputs);
        var run = new PooledRunContext(context.UserId, context.ExecutionId, ScriptHostServices.CurrentTriggerChain);
        var written = WriteInputs(inputs, context);
        var forwarding = host.Scope.Runtime.Forwarding;
        return forwarding.DestinationOf(owner.PluginTypeId) is { } destination
            ? await ForwardAsync(forwarding, destination, run, host.Scope.Runtime.Clock.UtcNow, inputs, written, context, cancellationToken).ConfigureAwait(false)
            : await ExecuteHereAsync(host, run, inputs, written, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, object?>> ForwardAsync(
        PooledBlockForwarding forwarding,
        PoolTypeForwardDestination destination,
        PooledRunContext run,
        DateTimeOffset hostTime,
        IReadOnlyDictionary<string, object?> inputs,
        Dictionary<string, JsonElement> written,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var reveal = written.Keys.Any(sensitiveInputs.Contains)
            ? new PooledBlockReveal(context.Secrets, new Dictionary<string, object?>(inputs, StringComparer.Ordinal))
            : null;
        try
        {
            var response = await forwarding.ExecuteAsync(
                destination,
                new BlockExecuteRequest(
                    blockTypeId, written, context.NodeId, context.ExecutionId, context.UserId, context.DeclaredOutputs ?? [], reveal is null ? null : Guid.NewGuid(),
                    PooledInputTypes.Of(context.Types, written.Keys), hostTime),
                run,
                Guid.NewGuid(),
                reveal,
                cancellationToken).ConfigureAwait(false);
            return ReadOutputs(response, context);
        }
        catch (Exception exception) when (exception is not (PooledBlockCodedException or PooledBlockException))
        {
            throw ForwardFailure(exception, cancellationToken);
        }
    }

    private Exception ForwardFailure(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            TimeoutException when !cancellationToken.IsCancellationRequested => PooledBlockFailures.ForwardTimeout(blockTypeId),
            JsonException when !cancellationToken.IsCancellationRequested => PooledBlockFailures.ForwardUnreadable(blockTypeId),
            _ => Failure(exception, cancellationToken),
        };

    private async Task<IReadOnlyDictionary<string, object?>> ExecuteHereAsync(
        PooledBlockHostServices host,
        PooledRunContext run,
        IReadOnlyDictionary<string, object?> inputs,
        Dictionary<string, JsonElement> written,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        PooledScope scope;
        try
        {
            scope = await host.Scope.PoolScopeAsync(owner, host.Facade, run, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not ObjectDisposedException)
        {
            throw Failure(exception, cancellationToken);
        }

        var runtime = host.Scope.Runtime;
        var reveal = OpenReveal(runtime, scope, inputs, context, written.Keys, cancellationToken);
        try
        {
            var response = await scope.CallAsync(
                BlockTargets.Execute,
                new BlockExecuteRequest(
                    blockTypeId, written, context.NodeId, context.ExecutionId, context.UserId, context.DeclaredOutputs ?? [], reveal?.Handle,
                    PooledInputTypes.Of(context.Types, written.Keys), runtime.Clock.UtcNow),
                PoolPluginJson.Default.BlockExecuteRequest,
                PoolPluginJson.Default.BlockExecuteResponse,
                deadline: null,
                cancellationToken,
                PoolWork.Blocks,
                refuseWhenWorkPlacesTaken: !run.TriggerChain.IsEmpty).ConfigureAwait(false);
            return ReadOutputs(response, context);
        }
        catch (Exception exception) when (exception is not (PooledBlockCodedException or PooledBlockException))
        {
            throw Failure(exception, cancellationToken);
        }
        finally
        {
            if (reveal is not null)
            {
                await runtime.Handles.CloseAsync(reveal.Binding, reveal.Handle).ConfigureAwait(false);
            }
        }
    }

    private void RefuseInputsNamedAsOutputs(IReadOnlyDictionary<string, object?> inputs)
    {
        if (DynamicPortOutputs is not { } declared)
        {
            return;
        }

        var outputs = new HashSet<string>(declared, StringComparer.Ordinal);
        if (inputs.TryGetValue(DynamicOutputPortsKey, out var ports) && ports is string text)
        {
            outputs.UnionWith(DynamicOutputNames(text));
        }

        if (inputs.Keys.FirstOrDefault(outputs.Contains) is { } shared)
        {
            throw PooledBlockFailures.PortNameShared(blockTypeId, shared);
        }
    }

    private static IEnumerable<string> DynamicOutputNames(string ports)
    {
        using var document = JsonDocument.Parse(ports);
        return document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray()
                .Where(port => port.ValueKind == JsonValueKind.Object && port.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                .Select(port => port.GetProperty("name").GetString()!)
                .ToArray()
            : [];
    }

    private Dictionary<string, JsonElement> WriteInputs(IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context)
    {
        var written = new Dictionary<string, JsonElement>(inputs.Count, StringComparer.Ordinal);
        foreach (var (name, value) in inputs)
        {
            written[name] = WriteInput(name, value, context);
        }

        return written;
    }

    private JsonElement WriteInput(string name, object? value, WorkflowBlockContext context)
    {
        try
        {
            if (context.Types.TryGetValue(name, out var type))
            {
                return type.ToJson(value) ?? JsonSerializer.SerializeToElement<object?>(null);
            }

            return value is null
                ? JsonSerializer.SerializeToElement<object?>(null)
                : JsonSerializer.SerializeToElement(value, value.GetType(), JsonSerializerOptionsDefaults.CanonicalWire);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or JsonException)
        {
            throw PooledBlockFailures.InputNotCarried(blockTypeId, name);
        }
    }

    private RevealLease? OpenReveal(
        PooledBlockRuntime runtime,
        PooledScope scope,
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        IReadOnlyCollection<string> sent,
        CancellationToken cancellationToken)
    {
        if (!sent.Any(sensitiveInputs.Contains))
        {
            return null;
        }

        if (runtime.Bindings.Find(scope.BindingId, scope.ReplicaId) is not { } binding)
        {
            throw cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken) : PooledBlockFailures.PoolLost(blockTypeId);
        }

        try
        {
            var handle = runtime.Handles.Open(binding, new PooledBlockReveal(context.Secrets, new Dictionary<string, object?>(inputs, StringComparer.Ordinal)), closeWhenIdle: false);
            return new RevealLease(binding, handle);
        }
        catch (PoolCallException exception)
        {
            throw new PooledBlockException(PoolCallLimits.CutMessage(exception.Message));
        }
    }

    private Dictionary<string, object?> ReadOutputs(BlockExecuteResponse response, WorkflowBlockContext context)
    {
        var outputs = new Dictionary<string, object?>(response.Outputs.Count, StringComparer.Ordinal);
        foreach (var (name, element) in response.Outputs)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                outputs[name] = null;
            }
            else if (context.Types.TryGetValue(name, out var type))
            {
                try
                {
                    outputs[name] = type.FromJson(element);
                }
                catch (PersistedValueReadException)
                {
                    throw PooledBlockFailures.OutputTypeMismatch(blockTypeId, name);
                }
            }
            else
            {
                outputs[name] = element;
            }
        }

        return outputs;
    }

    private Exception Failure(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return exception is OperationCanceledException canceled && canceled.CancellationToken == cancellationToken
                ? exception
                : new OperationCanceledException(cancellationToken);
        }

        return exception switch
        {
            PooledPluginCallException call => PooledBlockFailures.Map(call, blockTypeId),
            PooledWorkPlacesTakenException => PooledBlockFailures.NestedPlacesTaken(blockTypeId, owner.PluginTypeId),
            NotSupportedException or TimeoutException => new PooledBlockException(PoolCallLimits.CutMessage(exception.Message)),
            OperationCanceledException => new PooledBlockException($"The pool call of the block '{blockTypeId}' was cancelled while its node was not."),
            _ => exception,
        };
    }

    private sealed record RevealLease(PooledBinding Binding, Guid Handle);
}
