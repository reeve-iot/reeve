using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Tests.Realtime;

public class AutomationNotificationSinkFanOutTests
{
    private static readonly Guid Owner = Guid.Parse("6f4d2b10-0000-4000-8000-000000000004");

    private static AutomationNotificationService Create(IClientProxy hub, params (Guid Id, INotificationSink Sink)[] sinks)
    {
        var clients = Substitute.For<IHubClients>();
        clients.User(Arg.Any<string>()).Returns(hub);
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);

        var plugins = Substitute.For<IPluginInstanceManager>();
        plugins.GetOutputPlugins().Returns(sinks.Select(s => (s.Id, (IOutputPlugin)s.Sink)).ToList());
        return new AutomationNotificationService(hubContext, plugins);
    }

    private static AutomationNotificationService Create(params (Guid Id, INotificationSink Sink)[] sinks) =>
        Create(Substitute.For<IClientProxy>(), sinks);

    private static INotificationSink Throwing(Exception exception)
    {
        var sink = Substitute.For<INotificationSink>();
        sink.SendNotificationAsync(default!, default!, default, default, default).ThrowsForAnyArgs(exception);
        return sink;
    }

    private static Task Sent(INotificationSink sink) =>
        sink.Received(1).SendNotificationAsync("Gate", "At the gate.", "warning", Owner, Arg.Any<CancellationToken>());

    [Fact]
    public async Task One_failing_sink_fails_the_call_with_its_own_error_after_the_others_were_sent_to()
    {
        var healthy = Substitute.For<INotificationSink>();
        var service = Create((Guid.NewGuid(), Throwing(new HttpRequestException("ntfy unreachable"))), (Guid.NewGuid(), healthy));

        var act = () => service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null);

        await act.Should().ThrowExactlyAsync<HttpRequestException>();
        await Sent(healthy);
    }

    [Fact]
    public async Task Several_failing_sinks_fail_the_call_naming_each_of_them()
    {
        var first = Guid.Parse("00000000-0000-4000-8000-0000000000aa");
        var second = Guid.Parse("00000000-0000-4000-8000-0000000000bb");
        var service = Create(
            (first, Throwing(new InvalidOperationException("smtp refused"))),
            (second, Throwing(new HttpRequestException("webhook 502"))));

        var act = () => service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null);

        var thrown = (await act.Should().ThrowExactlyAsync<AggregateException>()).Which;
        thrown.InnerExceptions.Select(e => e.GetType())
            .Should().BeEquivalentTo([typeof(InvalidOperationException), typeof(HttpRequestException)]);
        thrown.Message.Should().Contain(first.ToString()).And.Contain(second.ToString());
    }

    [Fact]
    public async Task A_failing_client_hub_does_not_keep_the_sinks_from_being_sent_to()
    {
        var hub = Substitute.For<IClientProxy>();
        hub.SendCoreAsync(default!, default!, default).ThrowsForAnyArgs(new InvalidOperationException("backplane down"));
        var sink = Substitute.For<INotificationSink>();
        var service = Create(hub, (Guid.NewGuid(), sink));

        var act = () => service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        await Sent(sink);
    }

    [Fact]
    public async Task Cancelling_the_run_surfaces_as_a_cancellation_not_as_a_delivery_failure()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var sink = Substitute.For<INotificationSink>();
        sink.SendNotificationAsync(default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(new OperationCanceledException(cancelled.Token));
        var service = Create((Guid.NewGuid(), sink), (Guid.NewGuid(), Throwing(new HttpRequestException("ntfy unreachable"))));

        var act = () => service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Every_target_delivering_completes_the_call()
    {
        var first = Substitute.For<INotificationSink>();
        var second = Substitute.For<INotificationSink>();
        var service = Create((Guid.NewGuid(), first), (Guid.NewGuid(), second));

        await service.SendNotificationAsync(Owner, "Gate", "At the gate.", "warning", null);

        await Sent(first);
        await Sent(second);
    }
}
