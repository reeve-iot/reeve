using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceUpdatesClientStreamTests
{
    private static (DeviceUpdatesClient Client, FakeDeviceHubConnectionFactory Factory) Build()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = new DeviceUpdatesClient(
            new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory, new FakeMainThreadDispatcher(), new FakeNetworkAvailability(), new TimerObservingClock(), new RecordingLogger<DeviceUpdatesClient>());
        return (client, factory);
    }

    private static List<object?> StreamCalls(FakeDeviceHubConnection connection) =>
        connection.Invocations.Where(i => i.Method == DeviceUpdatesClient.SetDeviceStreamMethod).Select(i => i.Argument).ToList();

    private sealed class RetryGate
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waits { get; private set; }

        public Task Wait()
        {
            Waits++;
            return release.Task;
        }

        public void Release() => release.TrySetResult();
    }

    private static (DeviceUpdatesClient Client, FakeDeviceHubConnectionFactory Factory, RetryGate Retry) BuildWithRetryGate()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var retry = new RetryGate();
        var client = new DeviceUpdatesClient(
            new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
            new FakeMainThreadDispatcher(), new FakeNetworkAvailability(), new TimerObservingClock(), new RecordingLogger<DeviceUpdatesClient>())
        {
            UnmuteRetryWait = retry.Wait,
        };
        return (client, factory, retry);
    }

    [Fact]
    public async Task The_stream_identity_stays_across_messages()
    {
        var (client, factory) = Build();
        client.UnbrokenStream.Should().BeNull();
        await client.StartAsync();
        var identity = client.UnbrokenStream;

        factory.Created[0].Raise("deviceStateChanged", new DeviceStateChangedEvent(
            Guid.NewGuid(), null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "Fresh"));

        identity.Should().NotBeNull();
        client.UnbrokenStream.Should().BeSameAs(identity);
    }

    [Fact]
    public async Task The_stream_identity_is_null_when_muted_or_disconnected()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Created[0].InvokeBlocker = release.Task;

        var muting = client.SetAppVisibleAsync(false);
        client.UnbrokenStream.Should().BeNull("messages may already be dropped once the mute is on its way");
        release.SetResult();
        await muting;
        client.UnbrokenStream.Should().BeNull();

        await client.SetAppVisibleAsync(true);
        var lost = client.UnbrokenStream;
        lost.Should().NotBeNull();
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = reconnect.Task });
        var resynchronised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Resynchronised += () => resynchronised.TrySetResult();
        factory.Created[0].Lose();
        client.UnbrokenStream.Should().BeNull();
        await factory.CreatedAsync(2).WaitAsync(TimeSpan.FromSeconds(10));
        client.UnbrokenStream.Should().BeNull();

        reconnect.SetResult();
        await resynchronised.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.UnbrokenStream.Should().NotBeNull().And.NotBeSameAs(lost);
        await client.StopAsync();
    }

    [Fact]
    public async Task The_stream_identity_is_new_before_the_resync_is_raised()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        var first = client.UnbrokenStream;
        object? atResync = null;
        client.Resynchronised += () => atResync = client.UnbrokenStream;

        await client.SetAppVisibleAsync(false);
        await client.SetAppVisibleAsync(true);

        atResync.Should().NotBeNull().And.NotBeSameAs(first);
    }

    [Fact]
    public async Task A_visible_app_connects_without_touching_the_stream()
    {
        var (client, factory) = Build();

        await client.StartAsync();

        factory.Created[0].Invocations.Should().BeEmpty("an older server must never see the new method while the app is on screen");
    }

    [Fact]
    public async Task Hiding_the_app_mutes_the_stream_and_showing_it_unmutes_and_resyncs()
    {
        var (client, factory) = Build();
        var resyncs = 0;
        client.Resynchronised += () => resyncs++;
        await client.StartAsync();

        await client.SetAppVisibleAsync(false);
        resyncs.Should().Be(0, "nothing was missed yet");
        await client.SetAppVisibleAsync(true);

        StreamCalls(factory.Created[0]).Should().Equal(false, true);
        resyncs.Should().Be(1, "every frame sent while muted was dropped, so the screens must reload");
    }

    [Fact]
    public async Task A_start_that_completes_while_hidden_mutes_straight_away()
    {
        var (client, factory) = Build();
        await client.SetAppVisibleAsync(false);

        await client.StartAsync();

        StreamCalls(factory.Created[0]).Should().Equal(false);
    }

    [Fact]
    public async Task A_replacement_connection_made_while_hidden_is_muted_again()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        await client.SetAppVisibleAsync(false);

        await factory.LoseAndReplaceAsync(client, visible: false);

        StreamCalls(factory.Created[1]).Should().Equal([false], "OnConnectedAsync put the new connection back in the device group");
    }

    [Fact]
    public async Task A_replacement_connection_made_while_visible_resyncs_without_an_invocation()
    {
        var (client, factory) = Build();
        var resyncs = 0;
        client.Resynchronised += () => resyncs++;
        await client.StartAsync();

        await factory.LoseAndReplaceAsync(client, visible: true);

        factory.Created[1].Invocations.Should().BeEmpty();
        resyncs.Should().Be(1, "frames sent during the gap were lost, and nothing else would ever reload them");
    }

    [Fact]
    public async Task A_first_connection_that_needed_more_than_one_try_resyncs()
    {
        var (client, factory) = Build();
        factory.Enqueue(new FakeDeviceHubConnection { StartFault = () => new IOException("server down") });
        var resynchronised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Resynchronised += () => resynchronised.TrySetResult();
        await client.StartAsync();

        await client.StartAsync();

        await resynchronised.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_hold_keeps_the_stream_flowing_while_hidden_and_releasing_it_mutes_once()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        var otherHold = client.HoldDeviceStream();
        var hold = client.HoldDeviceStream();

        await client.SetAppVisibleAsync(false);
        StreamCalls(factory.Created[0]).Should().BeEmpty("the controls panel is showing over another app and needs live state");

        hold.Dispose();
        hold.Dispose();
        await client.SetAppVisibleAsync(false);
        StreamCalls(factory.Created[0]).Should().BeEmpty("a double dispose must not release a second, unrelated hold");

        otherHold.Dispose();
        await client.SetAppVisibleAsync(false);
        StreamCalls(factory.Created[0]).Should().Equal(false);
    }

    [Fact]
    public async Task A_failed_stream_change_is_reported_to_the_app_log()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var client = new DeviceUpdatesClient(
            new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
            new FakeMainThreadDispatcher(), new FakeNetworkAvailability(), new TimerObservingClock(), logger);
        await client.StartAsync();
        var cause = new HubException("backplane down");
        factory.Created[0].InvokeFault = () => cause;

        await client.SetAppVisibleAsync(false);

        logger.Entries.Should().ContainSingle(entry => entry.Exception == cause && entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_stream_change_that_keeps_failing_warns_once_per_outage()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var retry = new RetryGate();
        var client = new DeviceUpdatesClient(
            new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
            new FakeMainThreadDispatcher(), new FakeNetworkAvailability(), new TimerObservingClock(), logger)
        {
            UnmuteRetryWait = retry.Wait,
        };
        await client.StartAsync();
        factory.Created[0].InvokeFault = () => new HubException("backplane down");

        await client.SetAppVisibleAsync(false);
        await client.SetAppVisibleAsync(true);

        logger.Entries.Count(entry => entry.Level >= LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task A_mute_that_failed_midway_is_undone_when_the_app_comes_back()
    {
        var (client, factory) = Build();
        var resyncs = 0;
        client.Resynchronised += () => resyncs++;
        await client.StartAsync();
        var connection = factory.Created[0];
        connection.InvokeFault = () => new HubException("An unexpected error occurred invoking 'SetDeviceStream' on the server.");

        await client.SetAppVisibleAsync(false);
        connection.InvokeFault = null;
        await client.SetAppVisibleAsync(true);

        StreamCalls(connection).Should().Equal([false, true],
            "the backplane may have left the group before it failed; an idempotent unmute is the only way to be sure");
        resyncs.Should().Be(1, "frames may have been lost since the failed mute");
    }

    [Fact]
    public async Task A_failed_unmute_is_retried_until_the_stream_flows_again()
    {
        var (client, factory, retry) = BuildWithRetryGate();
        var resyncs = 0;
        var resynchronised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Resynchronised += () =>
        {
            resyncs++;
            resynchronised.TrySetResult();
        };
        await client.StartAsync();
        await client.SetAppVisibleAsync(false);
        factory.Created[0].InvokeFault = () => new HubException("backplane timeout");

        await client.SetAppVisibleAsync(true);
        retry.Waits.Should().Be(1, "a foreground app left muted receives nothing until its connection drops — possibly days");

        factory.Created[0].InvokeFault = null;
        retry.Release();
        await resynchronised.Task.WaitAsync(TimeSpan.FromSeconds(10));

        StreamCalls(factory.Created[0]).Should().Equal(false, true, true);
        resyncs.Should().Be(1);
    }

    [Theory]
    [InlineData("backplane timeout")]
    public async Task A_failed_mute_is_not_retried_in_the_background(string error)
    {
        var (client, factory, retry) = BuildWithRetryGate();
        await client.StartAsync();
        factory.Created[0].InvokeFault = () => new HubException(error);

        await client.SetAppVisibleAsync(false);

        retry.Waits.Should().Be(0);
        StreamCalls(factory.Created[0]).Should().Equal(false);
    }

    [Fact]
    public async Task Hiding_after_a_failed_unmute_sends_the_mute_again()
    {
        var (client, factory, _) = BuildWithRetryGate();
        await client.StartAsync();
        await client.SetAppVisibleAsync(false);
        factory.Created[0].InvokeFault = () => new HubException("acknowledgement lost");
        await client.SetAppVisibleAsync(true);
        factory.Created[0].InvokeFault = null;

        await client.SetAppVisibleAsync(false);

        StreamCalls(factory.Created[0]).Should().Equal(false, true, false);
    }

    [Fact]
    public async Task Repeated_failed_unmutes_share_one_pending_retry()
    {
        var (client, factory, retry) = BuildWithRetryGate();
        await client.StartAsync();
        await client.SetAppVisibleAsync(false);
        factory.Created[0].InvokeFault = () => new HubException("backplane down");

        await client.SetAppVisibleAsync(true);
        await client.SetAppVisibleAsync(true);
        await client.SetAppVisibleAsync(true);

        StreamCalls(factory.Created[0]).Count(call => Equals(call, true)).Should().Be(3);
        retry.Waits.Should().Be(1, "one poller per failed trigger would keep polling for the whole outage");
    }

    [Fact]
    public async Task A_failed_invocation_is_retried_on_the_next_change()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        factory.Created[0].InvokeFault = () => new InvalidOperationException("connection closing");

        await client.SetAppVisibleAsync(false);
        factory.Created[0].InvokeFault = null;
        await client.SetAppVisibleAsync(false);

        StreamCalls(factory.Created[0]).Should().Equal([false, false], "a transport failure says nothing about the server state");
    }

    [Fact]
    public async Task The_first_connect_does_not_resync_but_a_restart_does()
    {
        var (client, _) = Build();
        var resyncs = 0;
        client.Resynchronised += () => resyncs++;

        await client.StartAsync();
        resyncs.Should().Be(0, "every screen loads its own snapshot on first use");

        await client.StopAsync();
        await client.StartAsync();

        resyncs.Should().Be(1, "nothing was delivered while stopped");
    }

    [Fact]
    public async Task A_restart_while_hidden_owes_its_resync_until_the_stream_flows()
    {
        var (client, _) = Build();
        var resyncs = 0;
        client.Resynchronised += () => resyncs++;
        await client.StartAsync();
        await client.StopAsync();
        await client.SetAppVisibleAsync(false);

        await client.StartAsync();
        resyncs.Should().Be(0, "a reload while muted would be stale again at once");

        await client.SetAppVisibleAsync(true);
        resyncs.Should().Be(1);
    }

    [Fact]
    public async Task Interleaved_wishes_settle_on_the_latest_one()
    {
        var (client, factory) = Build();
        await client.StartAsync();
        var release = new TaskCompletionSource();
        factory.Created[0].InvokeBlocker = release.Task;

        var hide = client.SetAppVisibleAsync(false);
        var show = client.SetAppVisibleAsync(true);
        var hideAgain = client.SetAppVisibleAsync(false);
        release.SetResult();
        await Task.WhenAll(hide, show, hideAgain);

        StreamCalls(factory.Created[0]).Should().Equal([false], "the queued applies read the wish when they run, and it is hidden");
    }
}
