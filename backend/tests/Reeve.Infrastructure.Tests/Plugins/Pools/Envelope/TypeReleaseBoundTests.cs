using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Envelope;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class TypeReleaseBoundTests
{
    [Fact]
    public void A_silo_that_never_answers_is_settled_before_the_backend_stops_waiting_for_the_release()
    {
        TypeReleaseFanOut.Bound.Should().BeLessThan(PoolClientSettings.Default.ResponseTimeout);
    }
}
