namespace Reeve.Infrastructure.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessGcStateCollection
{
    public const string Name = "Process-wide GC state";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessDefaultProxyCollection
{
    public const string Name = "Process-wide default HTTP proxy";
}
