using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class InertTriggerServices
{
    public static PooledTriggerServices Create() =>
        new(Substitute.For<ITypeScopes>(), new PooledBindings(), new FixedPoolAssignments(), new PooledTriggerArms(), NullLoggerFactory.Instance, new PoolFailures());
}
