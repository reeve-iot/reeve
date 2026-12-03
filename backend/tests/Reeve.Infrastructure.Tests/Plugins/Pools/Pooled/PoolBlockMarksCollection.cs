using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PoolBlockMarksCollection
{
    public const string Name = "PoolBlockMarks";
}
