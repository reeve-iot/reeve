using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Infrastructure.Plugins.Cluster;

internal interface ITimedConnectionLease : IPluginConnectionLease
{
    TimeSpan RemainingValidity { get; }
}
