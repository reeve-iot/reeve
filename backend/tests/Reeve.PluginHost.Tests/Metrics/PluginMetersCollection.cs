using Xunit;

namespace Reeve.PluginHost.Tests.Metrics;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginMetersCollection
{
    public const string Name = "plugin-meters";
}
