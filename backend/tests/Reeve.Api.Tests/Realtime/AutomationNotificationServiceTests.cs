using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Notifications;
using Reeve.Contracts.Automations;

namespace Reeve.Api.Tests.Realtime;

public class AutomationNotificationServiceTests
{
    private static readonly Guid Owner = Guid.Parse("6f4d2b10-0000-4000-8000-000000000004");

    private readonly IUserNotificationStore store = Substitute.For<IUserNotificationStore>();
    private readonly IOutboxKick outbox = Substitute.For<IOutboxKick>();
    private readonly IClientProxy hub = Substitute.For<IClientProxy>();
    private readonly AutomationNotificationService service;

    public AutomationNotificationServiceTests()
    {
        var clients = Substitute.For<IHubClients>();
        clients.Group(InboxHubGroups.ForUser(Owner)).Returns(hub);
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        store.AddAsync(Owner, "Gate", "At the gate.", "warning", null, Arg.Any<CancellationToken>()).Returns(41L);
        service = new AutomationNotificationService(hubContext, store, outbox, NullLogger<AutomationNotificationService>.Instance);
    }

    private Task SendAsync(CancellationToken cancellationToken = default) =>
        service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null, cancellationToken);

    [Fact]
    public async Task The_frame_carries_the_id_of_the_stored_message_and_the_channels_are_woken()
    {
        await SendAsync();

        await hub.Received(1).SendCoreAsync("notification",
            Arg.Is<object?[]>(arguments => ((AutomationNotificationEvent)arguments[0]!).Id == 41L), Arg.Any<CancellationToken>());
        outbox.Received(1).Kick();
    }

    [Fact]
    public async Task A_failing_client_connection_does_not_fail_a_stored_notification()
    {
        hub.SendCoreAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("backplane down"));

        await SendAsync();

        outbox.Received(1).Kick();
    }

    [Fact]
    public async Task A_notification_that_cannot_be_stored_fails_with_a_plain_reason_and_reaches_nobody()
    {
        var cause = new InvalidOperationException("connection refused");
        store.AddAsync(default, default!, default!, default!, default, default).ThrowsAsyncForAnyArgs(cause);

        var send = () => SendAsync();

        (await send.Should().ThrowExactlyAsync<NotificationNotStoredException>()).Which.InnerException.Should().BeSameAs(cause);
        hub.ReceivedCalls().Should().BeEmpty();
        outbox.DidNotReceive().Kick();
    }

    [Fact]
    public async Task Cancelling_the_run_surfaces_as_a_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        store.AddAsync(default, default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(new OperationCanceledException(cancelled.Token));

        var send = () => SendAsync(cancelled.Token);

        await send.Should().ThrowAsync<OperationCanceledException>();
    }
}
