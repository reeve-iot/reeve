using NSubstitute;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;

internal static class SoleLeader
{
    public static IClusterMutexProvider Provider()
    {
        var provider = Substitute.For<IClusterMutexProvider>();
        provider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var mutex = Substitute.For<IClusterMutex>();
            mutex.IsValidAsync(Arg.Any<CancellationToken>()).Returns(true);
            return Task.FromResult<IClusterMutex?>(mutex);
        });
        return provider;
    }
}
