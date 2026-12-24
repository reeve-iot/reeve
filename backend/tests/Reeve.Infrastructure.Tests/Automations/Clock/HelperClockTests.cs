using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Clock;

public sealed class HelperClockTests
{
    private readonly HelperGraphTestState _helpers = new();
    private readonly RecordingHelperRequests _requests = new();

    [Fact]
    public void Every_helper_that_reads_the_time_is_evaluated()
    {
        var hourly = Helper("now:hour");
        var daily = Helper("now:dayofweek", "helper:vacation_mode");

        Clock().RequestClockDependents().Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([hourly, daily]);
    }

    [Theory]
    [InlineData("device:kitchen:temperature")]
    [InlineData("helper:party_counter")]
    [InlineData("nowcast")]
    [InlineData("nowhere:value")]
    [InlineData("device:now:temperature")]
    public void A_helper_that_does_not_read_the_time_is_left_alone(string key)
    {
        Helper(key);

        Clock().RequestClockDependents();

        _requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public void Every_helper_with_a_dependency_is_evaluated_when_all_are_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var onTime = Helper("now:minute");

        Clock().RequestAllWithDependencies().Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([onDevice, onTime]);
    }

    [Fact]
    public void Helpers_that_are_not_loaded_are_reported_as_not_asked_for()
    {
        Clock().RequestClockDependents().Should().BeFalse();
        Clock().RequestAllWithDependencies().Should().BeFalse();

        _requests.Requested.Should().BeEmpty();
    }

    private Guid Helper(params string[] keys)
    {
        var id = Guid.NewGuid();
        _helpers.SetDependencies(id, keys);
        return id;
    }

    private HelperClock Clock() => new(_helpers.Graphs, _requests, Options.Create(new HelpersOptions()));
}
