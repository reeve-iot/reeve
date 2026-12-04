using System.Runtime.CompilerServices;
using System.Text.Json;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal sealed class BlockTypeEndpoints : IPoolTypeEndpoints
{
    private readonly object gate = new();
    private readonly ConditionalWeakTable<PoolTypeContext, IReadOnlyList<IWorkflowBlockFactory>> factories = new();

    public void Register(PoolSession session, PoolTypeHost types, PoolInstanceHost instances) =>
        types.Handle(
            session,
            BlockTargets.Execute,
            PoolPluginJson.Default.BlockExecuteRequest,
            PoolPluginJson.Default.BlockExecuteResponse,
            ExecuteAsync,
            BlockFailures.FaultOf);

    private async Task<BlockExecuteResponse> ExecuteAsync(PoolTypeScope scope, BlockExecuteRequest request, CancellationToken cancellationToken)
    {
        var known = await FactoriesAsync(scope.Type, cancellationToken).ConfigureAwait(false);
        var factory = known.FirstOrDefault(candidate => string.Equals(candidate.BlockTypeId, request.BlockTypeId, StringComparison.Ordinal))
            ?? throw BlockFailures.Unknown(request.BlockTypeId);
        var inputs = PoolBlockValues.ReadInputs(factory, request.Inputs);
        var context = PoolBlockContext.Build(scope, request);

        IReadOnlyDictionary<string, object?> outputs;
        try
        {
            outputs = await factory.Create().ExecuteAsync(inputs, context, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The block answered no outputs.");
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw BlockFailures.TaskCancelled(exception);
        }

        var written = new Dictionary<string, JsonElement>(outputs.Count, StringComparer.Ordinal);
        foreach (var (name, value) in outputs)
        {
            try
            {
                written[name] = PluginValues.ToElement(value);
            }
            catch (PoolCallException exception) when (exception.Code == PluginCallCodes.ValueNotCarried)
            {
                throw BlockFailures.OutputNotCarried(name, value);
            }
        }

        return new BlockExecuteResponse(written);
    }

    private async Task<IReadOnlyList<IWorkflowBlockFactory>> FactoriesAsync(PoolTypeContext context, CancellationToken cancellationToken)
    {
        if (factories.TryGetValue(context, out var known))
        {
            return known;
        }

        var registrations = await context.RegistrationsAsync<IWorkflowBlockRegistration>(cancellationToken).ConfigureAwait(false);
        var read = new List<IWorkflowBlockFactory>();
        foreach (var registration in registrations)
        {
            try
            {
                read.AddRange(registration.GetWorkflowBlockFactories());
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new PoolCallException(
                    PluginCallCodes.FactoryFailed,
                    PoolCallLimits.CutMessage($"The registration {registration.GetType().FullName} of the plugin type {context.PluginTypeId} failed to list its blocks: {exception.GetBaseException().Message}"));
            }
        }

        lock (gate)
        {
            if (factories.TryGetValue(context, out known))
            {
                return known;
            }

            factories.Add(context, read);
            return read;
        }
    }
}
