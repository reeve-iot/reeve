using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class HostLifetimeRecoveryTerminatorTests
{
    [Fact]
    public async Task A_scheduled_stop_waits_for_the_flush_delay_on_the_clock_it_is_given_and_then_stops_once()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var time = new FakeTimeProvider();
        var terminator = new HostLifetimeRecoveryTerminator(lifetime, time, NullLogger<HostLifetimeRecoveryTerminator>.Instance);

        var scheduled = terminator.StopAfterFlushAsync("a peer asked for a restart");

        time.Advance(TimeSpan.FromMilliseconds(499));
        scheduled.IsCompleted.Should().BeFalse("the answer to the restart must leave before the host stops");
        lifetime.DidNotReceive().StopApplication();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await scheduled.WaitAsync(TimeSpan.FromMilliseconds(250));

        lifetime.Received(1).StopApplication();
    }
}
