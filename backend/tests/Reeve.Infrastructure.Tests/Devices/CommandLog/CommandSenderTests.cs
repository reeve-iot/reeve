using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.CommandLog;

public sealed class CommandSenderTests
{
    private static readonly Guid Reader = Guid.NewGuid();
    private static readonly Guid Sender = Guid.NewGuid();

    private static AccessState State(params string[] readerCodes) => AccessState.Build(new AccessRows(
        [(Reader, UserStatus.Active), (Sender, UserStatus.Active)],
        [.. readerCodes.Select(code => (Reader, code))],
        [], [], [])
    {
        Names = [(Reader, "Rita"), (Sender, "Sam")],
    });

    [Theory]
    [InlineData(PermissionCodes.AuditView)]
    [InlineData(PermissionCodes.UsersManage)]
    public void A_reader_of_the_audit_or_of_users_sees_who_sent_a_command(string code)
    {
        var state = State(code);

        state.SenderNameShownTo(Reader, Sender).Should().Be("Sam");
        state.ContextOf(Reader, [code]).Senders.Of(Sender).Should().Be("Sam");
    }

    [Fact]
    public void Any_other_reader_sees_only_their_own_name()
    {
        var state = State(PermissionCodes.DevicesControl);

        state.SenderNameShownTo(Reader, Sender).Should().BeNull();
        state.SenderNameShownTo(Reader, Reader).Should().Be("Rita");
        var senders = state.ContextOf(Reader, [PermissionCodes.DevicesControl]).Senders;
        senders.Of(Sender).Should().BeNull();
        senders.Of(Reader).Should().Be("Rita");
    }

    [Fact]
    public void A_sender_who_is_gone_or_unknown_has_no_name()
    {
        var state = State(PermissionCodes.AuditView);

        state.SenderNameShownTo(Reader, Guid.NewGuid()).Should().BeNull();
        state.SenderNameShownTo(Reader, null).Should().BeNull();
    }

    [Fact]
    public void The_viewer_snapshot_answers_the_name_the_state_shows_and_none_while_the_replica_does_not_serve()
    {
        var view = new SettableView(State(PermissionCodes.AuditView));
        var provider = new DeviceViewerSnapshotProvider(view);

        provider.SenderNameShownTo(Reader, Sender).Should().Be("Sam");
        view.State = null;
        provider.SenderNameShownTo(Reader, Sender).Should().BeNull();
    }

    private sealed class SettableView(AccessState? state) : IConfigView<AccessState>
    {
        public AccessState? State { get; set; } = state;

        public AccessState? TryGet() => State;
    }
}
