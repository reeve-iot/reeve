using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Tests.Shared;

internal static class TestPoolChecks
{
    public static PluginPoolCheck Accepting => Over(InertTypeVerification.Instance);

    public static PluginPoolCheck Over(IPooledTypeVerification verification) =>
        new(verification, HostRuntimeVersion.Current, NullLogger<PluginPoolCheck>.Instance);
}
