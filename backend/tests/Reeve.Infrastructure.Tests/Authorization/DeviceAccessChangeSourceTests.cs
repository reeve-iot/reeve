using AwesomeAssertions;
using Reeve.Infrastructure.Authorization;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class DeviceAccessChangeSourceTests
{
    [Fact]
    public void A_raise_tells_every_subscriber_until_it_leaves()
    {
        var source = new DeviceAccessChangeSource();
        var first = 0;
        var second = 0;
        using var staying = source.Subscribe(() => first++);
        var leaving = source.Subscribe(() => second++);

        source.Raise();
        leaving.Dispose();
        source.Raise();

        (first, second).Should().Be((2, 1));
    }

    [Fact]
    public void A_throwing_subscriber_is_reported_after_the_other_subscribers_run()
    {
        var source = new DeviceAccessChangeSource();
        var heard = 0;
        using var throwingOne = source.Subscribe(() => throw new InvalidOperationException("boom"));
        using var throwingTwo = source.Subscribe(() => throw new InvalidOperationException("boom"));
        using var staying = source.Subscribe(() => heard++);

        var act = () => source.Raise();

        act.Should().Throw<AggregateException>().Which.InnerExceptions.Should().HaveCount(2)
            .And.OnlyContain(exception => exception is InvalidOperationException);
        heard.Should().Be(1);
    }
}
