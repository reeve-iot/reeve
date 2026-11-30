using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelRevalidatorCallersTests : RevalidatorScenario
{
    private sealed class CallerSource(string objectType, Guid[] callers, bool fails = false) : IDeviceReferenceSource
    {
        public List<Guid> Scanned { get; } = [];
        public List<Guid> Asked { get; } = [];
        public string ObjectType => objectType;

        public Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DeviceReference>>([]);

        public Task<IReadOnlyList<DeviceReference>> ReadForObjectAsync(Guid objectId, CancellationToken cancellationToken)
        {
            Scanned.Add(objectId);
            return Task.FromResult<IReadOnlyList<DeviceReference>>([]);
        }

        public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken)
        {
            Asked.Add(calleeWorkflowId);
            return fails ? throw new InvalidOperationException("database down") : Task.FromResult<IReadOnlyList<Guid>>(callers);
        }
    }

    private static DeviceModelRevalidator Revalidator(params IDeviceReferenceSource[] sources)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new DeviceModelRevalidator(new CapturingStore([]), sources, clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), NullLogger<DeviceModelRevalidator>.Instance, Substitute.For<IDeviceModelAlerts>());
    }

    [Fact]
    public async Task Each_source_scans_its_own_callers_of_the_published_workflow()
    {
        var published = Guid.NewGuid();
        var workflows = new CallerSource("workflow", [Guid.NewGuid(), Guid.NewGuid()]);
        var automations = new CallerSource("automation", [Guid.NewGuid()]);
        var unrelated = new CallerSource("scene", []);

        await Revalidator(workflows, automations, unrelated).RevalidateCallersOfWorkflowAsync(published, CancellationToken.None);

        workflows.Asked.Should().Equal(published);
        automations.Asked.Should().Equal(published);
        workflows.Scanned.Should().HaveCount(2);
        automations.Scanned.Should().HaveCount(1);
        unrelated.Scanned.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_lookup_is_logged_and_the_publish_goes_on()
    {
        var failing = new CallerSource("workflow", [], fails: true);

        var act = () => Revalidator(failing).RevalidateCallersOfWorkflowAsync(Guid.NewGuid(), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_source_whose_lookup_fails_does_not_stop_the_others()
    {
        var failing = new CallerSource("workflow", [], fails: true);
        var automations = new CallerSource("automation", [Guid.NewGuid()]);

        await Revalidator(failing, automations).RevalidateCallersOfWorkflowAsync(Guid.NewGuid(), CancellationToken.None);

        automations.Scanned.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_source_that_knows_no_callers_scans_nothing()
    {
        var plain = new FakeReferenceSource("workflow", []);

        var act = () => Revalidator(plain).RevalidateCallersOfWorkflowAsync(Guid.NewGuid(), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}
