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
    public async Task Every_helper_that_reads_the_time_is_evaluated()
    {
        var hourly = Helper("now:hour");
        var daily = Helper("now:dayofweek", "helper:vacation_mode");

        (await Clock().RequestClockDependentsAsync(CancellationToken.None)).Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([hourly, daily]);
    }

    [Theory]
    [InlineData("device:kitchen:temperature")]
    [InlineData("helper:party_counter")]
    [InlineData("nowcast")]
    [InlineData("nowhere:value")]
    [InlineData("device:now:temperature")]
    public async Task A_helper_that_does_not_read_the_time_is_left_alone(string key)
    {
        Helper(key);

        await Clock().RequestClockDependentsAsync(CancellationToken.None);

        _requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_helper_with_a_dependency_is_evaluated_when_all_are_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var onTime = Helper("now:minute");

        (await Clock().RequestAllWithDependenciesAsync(CancellationToken.None)).Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([onDevice, onTime]);
    }

    [Fact]
    public async Task Helpers_that_are_not_loaded_are_reported_as_not_asked_for()
    {
        (await Clock().RequestClockDependentsAsync(CancellationToken.None)).Should().BeFalse();
        (await Clock().RequestAllWithDependenciesAsync(CancellationToken.None)).Should().BeFalse();

        _requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_reaches_nobody_is_reported()
    {
        Helper("now:minute");
        _requests.AreReached = false;

        (await Clock().RequestAllWithDependenciesAsync(CancellationToken.None)).Should().BeFalse();
    }

    private Guid Helper(params string[] keys)
    {
        var id = Guid.NewGuid();
        _helpers.SetDependencies(id, keys);
        return id;
    }

    private HelperClock Clock() => new(_helpers.Graphs, _requests, Options.Create(new HelpersOptions()));
}
