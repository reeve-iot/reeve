using System.Runtime.CompilerServices;
using AwesomeAssertions;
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

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        released.IsAlive.Should().BeFalse("nothing but the collection's factory held the disposed host");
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
