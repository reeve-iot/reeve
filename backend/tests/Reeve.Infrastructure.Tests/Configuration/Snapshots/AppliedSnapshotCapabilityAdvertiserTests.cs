using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration.Snapshots;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCapabilityAdvertiserTests
{
    [Fact]
    public async Task A_host_advertises_the_applied_snapshot_capability()
    {
        var capabilities = new RecordingCapabilities();

        await new AppliedSnapshotCapabilityAdvertiser(capabilities).StartingAsync(CancellationToken.None);

        capabilities.Current.Should().Equal(AppliedSnapshotCapability.Name);
    }

    private sealed class RecordingCapabilities : IClusterCapabilities
    {
        public IReadOnlyList<string> Current { get; private set; } = [];

        public Task SetAsync(IEnumerable<string> capabilities, CancellationToken cancellationToken = default)
        {
            Current = [.. capabilities];
            return Task.CompletedTask;
        }
    }
}
