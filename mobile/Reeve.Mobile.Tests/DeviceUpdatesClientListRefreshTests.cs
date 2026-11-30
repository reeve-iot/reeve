using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceUpdatesClientListRefreshTests
{
    private static (DeviceUpdatesClient Client, FakeDeviceHubConnectionFactory Factory, FakeTimeProvider Clock) Build(double spreadFraction)
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var clock = new FakeTimeProvider();
        var client = new DeviceUpdatesClient(
            new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
            new FakeMainThreadDispatcher(), new RecordingLogger<DeviceUpdatesClient>())
        {
            ListRefreshClock = clock,
            ListRefreshSpreadFraction = () => spreadFraction,
        };
        return (client, factory, clock);
    }

    private static async Task ReconnectAsync(DeviceUpdatesClient client, FakeDeviceHubConnectionFactory factory)
    {
        factory.Created[0].SimulateReconnected();
        await client.SetAppVisibleAsync(true);
    }

    private static async Task ForegroundResumeAsync(DeviceUpdatesClient client)
    {
        await client.SetAppVisibleAsync(false);
        await client.SetAppVisibleAsync(true);
    }

    [Fact]
    public async Task A_hub_reconnect_resyncs_at_once_and_refreshes_the_lists_at_its_random_moment_within_five_seconds()
    {
        var (client, factory, clock) = Build(spreadFraction: 0.6);
        var resyncs = 0;
        var listRefreshes = 0;
        client.Resynchronised += () => resyncs++;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();

        await ReconnectAsync(client, factory);
        resyncs.Should().Be(1, "the baby monitor and the controls feed catch up straight away");
        listRefreshes.Should().Be(0, "every phone reloading its lists at the same instant is what the spread prevents");

        clock.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(1));
        listRefreshes.Should().Be(0);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        listRefreshes.Should().Be(1, "0.6 of the five-second spread is three seconds");
    }

    [Fact]
    public async Task Reconnects_while_a_list_refresh_is_pending_share_it_and_a_later_reconnect_schedules_another()
    {
        var (client, factory, clock) = Build(spreadFraction: 1.0);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();

        await ReconnectAsync(client, factory);
        clock.Advance(TimeSpan.FromSeconds(2));
        await ReconnectAsync(client, factory);
        clock.Advance(TimeSpan.FromSeconds(3));
        listRefreshes.Should().Be(1, "the second reconnect joined the refresh already pending");

        clock.Advance(TimeSpan.FromSeconds(10));
        listRefreshes.Should().Be(1);

        await ReconnectAsync(client, factory);
        clock.Advance(TimeSpan.FromSeconds(5));
        listRefreshes.Should().Be(2);
    }

    [Fact]
    public async Task A_spread_of_zero_still_refreshes_once_and_lets_the_next_reconnect_schedule_again()
    {
        var (client, factory, clock) = Build(spreadFraction: 0.0);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();

        await ReconnectAsync(client, factory);
        clock.Advance(TimeSpan.Zero);
        listRefreshes.Should().Be(1);

        await ReconnectAsync(client, factory);
        clock.Advance(TimeSpan.Zero);
        listRefreshes.Should().Be(2);
    }

    [Fact]
    public async Task Disposing_the_client_drops_a_pending_list_refresh()
    {
        var (client, factory, clock) = Build(spreadFraction: 0.5);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();
        await ReconnectAsync(client, factory);

        await client.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(10));

        listRefreshes.Should().Be(0);
    }

    [Fact]
    public async Task Stopping_the_client_drops_a_pending_list_refresh_and_the_next_start_reloads_at_once()
    {
        var (client, factory, clock) = Build(spreadFraction: 0.5);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();
        await ReconnectAsync(client, factory);

        await client.StopAsync();
        clock.Advance(TimeSpan.FromSeconds(10));
        listRefreshes.Should().Be(0, "a suspended app does not reload its lists in the background");

        await client.StartAsync();
        listRefreshes.Should().Be(1, "one phone coming back is not a herd, so its lists reload straight away");
    }

    [Fact]
    public async Task A_foreground_resume_after_a_mute_refreshes_the_lists_at_once()
    {
        var (client, _, _) = Build(spreadFraction: 1.0);
        var resyncs = 0;
        var listRefreshes = 0;
        client.Resynchronised += () => resyncs++;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();

        await ForegroundResumeAsync(client);

        resyncs.Should().Be(1);
        listRefreshes.Should().Be(1, "changes missed while muted must show as soon as the user opens the app");
    }

    [Fact]
    public async Task A_reconnect_while_muted_refreshes_the_lists_at_once_when_the_app_returns()
    {
        var (client, factory, clock) = Build(spreadFraction: 1.0);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();
        await client.SetAppVisibleAsync(false);

        factory.Created[0].SimulateReconnected();
        clock.Advance(TimeSpan.FromSeconds(10));
        listRefreshes.Should().Be(0, "nothing is reloaded while the app is hidden");

        await client.SetAppVisibleAsync(true);
        listRefreshes.Should().Be(1, "the reload follows this phone's return, not the server's restart");
    }

    [Fact]
    public async Task A_foreground_resume_while_a_spread_refresh_is_pending_replaces_it()
    {
        var (client, factory, clock) = Build(spreadFraction: 1.0);
        var listRefreshes = 0;
        client.ListRefreshDue += () => listRefreshes++;
        await client.StartAsync();
        await ReconnectAsync(client, factory);

        await ForegroundResumeAsync(client);
        listRefreshes.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(10));
        listRefreshes.Should().Be(1, "the immediate reload already covered what the spread one was for");
    }
}
