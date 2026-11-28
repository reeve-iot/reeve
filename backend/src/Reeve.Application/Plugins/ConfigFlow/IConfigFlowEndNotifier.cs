using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Plugins.ConfigFlow;

public interface IConfigFlowEndNotifier
{
    void Deliver(ConfigFlowEndTarget target, ConfigFlowEndReason reason, ReplicaProcess? owner);

    Task RunHereAsync(ConfigFlowEndTarget target, ConfigFlowEndReason reason, CancellationToken ct);
}
