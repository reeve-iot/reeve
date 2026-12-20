using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class ViewEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances) =>
        handlers.Handle(
            ViewTargets.Build,
            PoolPluginJson.Default.ViewBuildRequest,
            PoolPluginJson.Default.ViewAnswer,
            async (request, _, cancellationToken) =>
            {
                var provider = instances.ContractOf<IPluginViewProvider>(request.InstanceId);
                var content = await instances.InvokePluginAsync(
                    request.InstanceId,
                    token => provider.BuildViewAsync(request.ViewId, token),
                    cancellationToken).ConfigureAwait(false);
                return new ViewAnswer(content);
            });
}
