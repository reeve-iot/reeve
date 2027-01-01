using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Realtime;

public sealed class SignalRHelperRealtimeNotifierTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider time = new();
    private readonly IHubClients clients = Substitute.For<IHubClients>();
    private readonly IClientProxy proxy = Substitute.For<IClientProxy>();
    private readonly IHubClients deviceClients = Substitute.For<IHubClients>();
    private readonly IDeviceViewerSnapshotProvider viewers = Substitute.For<IDeviceViewerSnapshotProvider>();
    private readonly Channel<HelperValueChangedEvent> sent = Channel.CreateUnbounded<HelperValueChangedEvent>();
    private readonly SignalRHelperRealtimeNotifier notifier;
    private readonly Guid helper = Guid.NewGuid();

    public SignalRHelperRealtimeNotifierTests()
    {
        clients.Group(Arg.Any<string>()).Returns(proxy);
        clients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            sent.Writer.TryWrite((HelperValueChangedEvent)call.Arg<object?[]>()[0]!);
            return Task.CompletedTask;
        });
        var hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var deviceHub = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        deviceHub.Clients.Returns(deviceClients);
        deviceClients.Groups(Arg.Any<IReadOnlyList<string>>()).Returns(Substitute.For<IClientProxy>());
        notifier = new SignalRHelperRealtimeNotifier(
            hubContext, deviceHub, viewers, time, NullLogger<SignalRHelperRealtimeNotifier>.Instance);
    }

    public void Dispose() => notifier.Dispose();

    [Fact]
    public async Task The_first_change_is_sent_at_once()
    {
        notifier.ValueChanged(null, Change(1));

        (await NextAsync()).Version.Should().Be(1);
    }

    [Fact]
    public async Task A_run_of_changes_sends_the_first_and_after_a_second_only_the_latest()
    {
        notifier.ValueChanged(null, Change(1));
        await NextAsync();
        await SendingEndedAsync();
        notifier.ValueChanged(null, Change(2));
        notifier.ValueChanged(null, Change(4));
        notifier.ValueChanged(null, Change(3));

        time.Advance(Window - TimeSpan.FromMilliseconds(1));
        sent.Reader.TryRead(out _).Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));

        (await NextAsync()).Version.Should().Be(4);
        await SendingEndedAsync();
        time.Advance(Window);
        notifier.HeldHelpers.Should().Be(0);
        sent.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_helper_without_a_further_change_leaves_nothing_behind_after_a_second()
    {
        notifier.ValueChanged(null, Change(1));
        await NextAsync();
        await SendingEndedAsync();

        time.Advance(Window);

        notifier.HeldHelpers.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_send_does_not_stop_the_next_one()
    {
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(
            _ => throw new InvalidOperationException("no backplane"),
            call =>
            {
                sent.Writer.TryWrite((HelperValueChangedEvent)call.Arg<object?[]>()[0]!);
                return Task.CompletedTask;
            });
        notifier.ValueChanged(null, Change(1));
        await SendingEndedAsync();
        notifier.ValueChanged(null, Change(2));

        time.Advance(Window);

        (await NextAsync()).Version.Should().Be(2);
    }

    [Fact]
    public async Task No_second_send_starts_while_one_is_in_flight()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>()).Returns(
            call =>
            {
                sent.Writer.TryWrite((HelperValueChangedEvent)call.Arg<object?[]>()[0]!);
                return first.Task;
            },
            call =>
            {
                sent.Writer.TryWrite((HelperValueChangedEvent)call.Arg<object?[]>()[0]!);
                return Task.CompletedTask;
            });
        notifier.ValueChanged(null, Change(1));
        (await NextAsync()).Version.Should().Be(1);
        var inFlight = notifier.SendingOf(helper);
        notifier.ValueChanged(null, Change(2));

        time.Advance(Window);
        time.Advance(Window);

        notifier.SendingOf(helper).Should().BeSameAs(inFlight);
        sent.Reader.TryRead(out _).Should().BeFalse();

        first.SetResult();
        await inFlight.WaitAsync(Generous);
        time.Advance(Window);

        (await NextAsync()).Version.Should().Be(2);
    }

    [Fact]
    public async Task A_helper_of_no_device_goes_to_the_helper_readers()
    {
        notifier.ValueChanged(null, Change(1));
        await NextAsync();

        clients.Received(1).Groups(Arg.Is<IReadOnlyList<string>>(groups => groups.SequenceEqual(new[] { AdminHubGroups.HelperReaders })));
        deviceClients.Received(1).Groups(Arg.Is<IReadOnlyList<string>>(groups => groups.SequenceEqual(new[] { HelperHubGroups.Readers })));
    }

    [Fact]
    public async Task A_helper_of_a_device_goes_to_helper_managers_and_to_the_readers_who_may_see_the_device()
    {
        var device = Guid.NewGuid();
        var allowed = Guid.NewGuid();
        viewers.TryGetViewers(device).Returns(DeviceViewers.From([allowed]));

        notifier.ValueChanged(device, Change(1));
        await NextAsync();

        clients.Received(1).Groups(Arg.Is<IReadOnlyList<string>>(groups => groups.SequenceEqual(new[]
        {
            AdminHubGroups.Permission(PermissionCodes.HelpersManage), AdminHubGroups.HelperReader(allowed),
        })));
        clients.DidNotReceive().Group(Arg.Any<string>());
        deviceClients.Received(1).Groups(Arg.Any<IReadOnlyList<string>>());
    }

    private HelperValueChangedEvent Change(long version) =>
        new(helper, "true", "Ok", null, DateTimeOffset.UnixEpoch, null, version);

    private async Task<HelperValueChangedEvent> NextAsync() =>
        await sent.Reader.ReadAsync().AsTask().WaitAsync(Generous);

    private Task SendingEndedAsync() => notifier.SendingOf(helper).WaitAsync(Generous);
}
