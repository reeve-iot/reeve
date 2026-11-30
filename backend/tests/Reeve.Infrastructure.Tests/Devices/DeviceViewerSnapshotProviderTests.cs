using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceViewerSnapshotProviderTests
{
    private static readonly Guid Member = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();

    private static AccessState State(long version, UserStatus memberStatus = UserStatus.Active, bool hidden = false) =>
        AccessState.Build(new AccessRows(
            [(Member, memberStatus)],
            [(Member, PermissionCodes.DevicesView)],
            hidden ? [(Member, Device, DeviceAccessOverrideMode.Hidden)] : [],
            [], []), version);

    private sealed class MutableAccessView(AccessState? state) : IConfigView<AccessState>
    {
        public AccessState? State { get; set; } = state;
        public AccessState? TryGet() => State;
    }

    private static DeviceViewerSnapshotProvider CreateSut(IConfigView<AccessState> view) => new(view);

    [Fact]
    public void Answers_the_viewers_of_the_state_the_read_returns()
    {
        var sut = CreateSut(new MutableAccessView(State(1, hidden: true)));

        sut.TryGetViewers(Device)!.UserIds.Should().NotContain(Member, "the device is hidden from them");
        sut.TryGetViewers(Guid.NewGuid())!.UserIds.Should().Contain(Member, "any other device reaches the default audience");
    }

    [Fact]
    public void A_new_state_changes_the_audience_at_once()
    {
        var view = new MutableAccessView(State(1));
        var sut = CreateSut(view);
        sut.TryGetViewers(Device)!.UserIds.Should().Contain(Member);

        view.State = State(2, UserStatus.Disabled);

        sut.TryGetViewers(Device)!.UserIds.Should().NotContain(Member);
    }

    [Fact]
    public void Answers_null_when_the_replica_does_not_serve()
    {
        var sut = CreateSut(new MutableAccessView(null));

        sut.TryGetViewers(Device).Should().BeNull();
    }
}
