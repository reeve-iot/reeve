using Xunit;

namespace Reeve.PluginHost.Tests.Loading;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PoolBlockMarksCollection
{
    public const string Name = "PoolBlockMarks";
}
