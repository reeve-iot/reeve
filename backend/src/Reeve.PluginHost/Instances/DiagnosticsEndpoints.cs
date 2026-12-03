using System.Text.Json;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class DiagnosticsEndpoints : IPoolInstanceEndpoints
{
    public void Register(PoolSession session, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        session.Handle(
            DiagnosticsTargets.Collect,
            json.InstanceRef,
            json.DiagnosticsData,
            async (request, _, cancellationToken) =>
            {
                var diagnostics = instances.ContractOf<IPluginDiagnostics>(request.InstanceId);
                return await instances.InvokePluginAsync(
                    request.InstanceId,
                    async token => new DiagnosticsData(ToElements(await diagnostics.CollectAsync(token).ConfigureAwait(false))),
                    cancellationToken).ConfigureAwait(false);
            });
        session.Handle(
            DiagnosticsTargets.View,
            json.InstanceRef,
            json.DiagnosticsViewAnswer,
            async (request, _, cancellationToken) =>
            {
                var diagnosticsView = instances.ContractOf<IPluginDiagnosticsView>(request.InstanceId);
                var view = await instances.InvokePluginAsync(request.InstanceId, diagnosticsView.BuildViewAsync, cancellationToken).ConfigureAwait(false);
                return new DiagnosticsViewAnswer(view);
            });
    }

    private static Dictionary<string, JsonElement> ToElements(IReadOnlyDictionary<string, object?> collected)
    {
        var elements = new Dictionary<string, JsonElement>(collected.Count, StringComparer.Ordinal);
        foreach (var (key, value) in collected)
        {
            try
            {
                elements[key] = PluginValues.ToElement(value);
            }
            catch (PoolCallException exception) when (exception.Code == PluginCallCodes.ValueNotCarried)
            {
                throw new PoolCallException(
                    PluginCallCodes.ValueNotCarried,
                    PoolCallLimits.CutMessage($"The diagnostics value '{PoolCallLimits.CutTo(key, PoolCallLimits.MaxErrorDataKeyLength)}' of type {value?.GetType().FullName} cannot be carried as JSON."));
            }
        }

        return elements;
    }
}
