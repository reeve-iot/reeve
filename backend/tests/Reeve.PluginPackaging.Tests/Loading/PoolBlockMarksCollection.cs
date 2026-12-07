using Xunit;

namespace Reeve.PluginPackaging.Tests.Loading;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PoolBlockMarksCollection
{
    public const string Name = "PoolBlockMarks";
}
