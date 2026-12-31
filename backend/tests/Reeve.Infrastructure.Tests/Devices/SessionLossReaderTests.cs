using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class SessionLossReaderTests
{
    private readonly IAdapterSessionPresence presence = Substitute.For<IAdapterSessionPresence>();
    private readonly SettableConfigView<DeploymentState> deployments = new(DeploymentStates.Of());

    private SessionLossReader Reader => new(presence, deployments, NullLogger<SessionLossReader>.Instance);

    [Fact]
    public async Task Only_an_absent_session_is_lost()
    {
        var absent = Given(AdapterSessionReading.Absent);
        var present = Given(AdapterSessionReading.Present);
        var unknown = Given(AdapterSessionReading.Unknown);
        var noSession = Given(AdapterSessionReading.NotSessionInstance);

        var read = await Reader.ReadLostAsync([absent, present, unknown, noSession], CancellationToken.None);

        read.Lost.Should().BeEquivalentTo([absent]);
        read.DeploymentsLoaded.Should().BeTrue();
    }

    [Fact]
    public async Task Each_distinct_instance_is_read_once_however_many_devices_it_has()
    {
        var absent = Given(AdapterSessionReading.Absent);
        var present = Given(AdapterSessionReading.Present);

        await Reader.ReadLostAsync(Enumerable.Repeat(absent, 44).Concat(Enumerable.Repeat(present, 3)), CancellationToken.None);

        await presence.Received(1).ReadRememberedAsync(Arg.Any<DeploymentState>(), absent, Arg.Any<CancellationToken>());
        await presence.Received(1).ReadRememberedAsync(Arg.Any<DeploymentState>(), present, Arg.Any<CancellationToken>());
        await presence.DidNotReceiveWithAnyArgs().ReadAsync(default, default);
    }

    [Fact]
    public async Task One_instance_whose_read_fails_keeps_the_answers_of_the_others()
    {
        var before = Given(AdapterSessionReading.Absent);
        var failing = Guid.NewGuid();
        var after = Given(AdapterSessionReading.Absent);
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), failing, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("grain unavailable"));

        var read = await Reader.ReadLostAsync([before, failing, after], CancellationToken.None);

        read.Lost.Should().BeEquivalentTo([before, after]);
    }

    [Fact]
    public async Task A_deployment_not_loaded_yet_loses_nothing_and_says_so()
    {
        deployments.Set(null);

        var read = await Reader.ReadLostAsync([Given(AdapterSessionReading.Absent)], CancellationToken.None);

        read.Lost.Should().BeEmpty();
        read.DeploymentsLoaded.Should().BeFalse();
        presence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task No_instance_reads_nothing()
    {
        (await Reader.ReadLostAsync([], CancellationToken.None)).Lost.Should().BeEmpty();

        presence.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_request_is_not_swallowed()
    {
        using var cancellation = new CancellationTokenSource();
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<AdapterSessionReading>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

        var read = () => Reader.ReadLostAsync([Guid.NewGuid()], cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private Guid Given(AdapterSessionReading reading)
    {
        var instance = Guid.NewGuid();
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), instance, Arg.Any<CancellationToken>()).Returns(reading);
        return instance;
    }
}
