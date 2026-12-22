using System.Runtime.CompilerServices;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DerivedHostReleaseTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_disposed_derived_host_is_collectable_once_the_next_host_is_built()
    {
        var released = await BuildAndDisposeAsync(factory);

        await using (var next = factory.WithWebHostBuilder(_ => { }))
        {
            _ = next.Services;
        }

        await Waits.UntilAsync(
            () => IsCollected(released),
            "the disposed host is collected, at the latest once its silo's grace for closing connections to dead silos ends");
    }

    private static bool IsCollected(WeakReference released)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return !released.IsAlive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> BuildAndDisposeAsync(ReeveApiFactory factory)
    {
        var derived = factory.WithWebHostBuilder(_ => { });
        var released = new WeakReference(derived.Services);
        await derived.DisposeAsync();
        return released;
    }
}
