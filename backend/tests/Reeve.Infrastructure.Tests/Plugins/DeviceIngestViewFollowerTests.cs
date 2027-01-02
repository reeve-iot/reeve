using AwesomeAssertions;
using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestViewFollowerTests : IDisposable
{
    private static readonly Guid Lamp = Guid.NewGuid();
    private static readonly Guid LampSource = Guid.NewGuid();
    private static readonly Guid Plug = Guid.NewGuid();

    private readonly List<Guid> reads = [];
    private readonly DeviceIngestViewCache cache;
    private readonly DeviceIngestViewFollower follower;

    public DeviceIngestViewFollowerTests()
    {
        cache = new DeviceIngestViewCache(
            (id, _) =>
            {
                reads.Add(id);
                return Task.FromResult<DeviceIngestView?>(
                    DeviceIngestViewCacheTests.ViewOf(id, id == Lamp ? [LampSource] : []));
            },
            new TestClock(DateTimeOffset.UnixEpoch),
            new FakeDeviceView());
        follower = new DeviceIngestViewFollower(() => cache);
    }

    [Theory]
    [InlineData(ChangeKind.Device, false)]
    [InlineData(ChangeKind.Device, true)]
    [InlineData(ChangeKind.DeviceHealth, false)]
    [InlineData(ChangeKind.DeviceFinding, false)]
    public async Task A_named_device_is_read_again_and_the_others_are_kept(ChangeKind kind, bool removed)
    {
        await WarmAsync();
        reads.Clear();

        await follower.ApplyAsync([new Change(kind, Lamp, removed)], CancellationToken.None);
        await WarmAsync();

        reads.Should().Equal(Lamp);
    }

    [Fact]
    public async Task A_named_source_drops_the_device_that_holds_it()
    {
        await WarmAsync();
        reads.Clear();

        await follower.ApplyAsync([new Change(ChangeKind.DeviceSource, LampSource)], CancellationToken.None);
        await WarmAsync();

        reads.Should().Equal(Lamp);
    }

    [Fact]
    public async Task A_change_without_an_id_empties_the_view()
    {
        await WarmAsync();
        reads.Clear();
        cache.RememberUnknownSource(Lamp, "unadopted", cache.LookupToken);

        await follower.ApplyAsync([new Change(ChangeKind.Device)], CancellationToken.None);

        cache.IsUnknownSource(Lamp, "unadopted").Should().BeFalse();
        await WarmAsync();
        reads.Should().Equal(Lamp, Plug);
    }

    [Fact]
    public async Task A_removal_without_an_id_changes_nothing_here()
    {
        await WarmAsync();
        reads.Clear();

        await follower.ApplyAsync([new Change(ChangeKind.DeviceSource, Removed: true)], CancellationToken.None);
        await WarmAsync();

        reads.Should().BeEmpty();
    }

    [Fact]
    public async Task Messages_that_may_have_been_lost_empty_the_view()
    {
        await WarmAsync();
        reads.Clear();
        cache.RememberUnknownSource(Lamp, "unadopted", cache.LookupToken);

        await follower.ReconcileAsync(CancellationToken.None);

        cache.IsUnknownSource(Lamp, "unadopted").Should().BeFalse();
        await WarmAsync();
        reads.Should().Equal(Lamp, Plug);
    }

    public void Dispose() => cache.Dispose();

    private async Task WarmAsync()
    {
        await cache.GetAsync(Lamp, CancellationToken.None);
        await cache.GetAsync(Plug, CancellationToken.None);
    }
}
