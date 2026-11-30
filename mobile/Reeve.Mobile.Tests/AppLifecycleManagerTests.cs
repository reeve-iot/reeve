using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public class AppLifecycleManagerTests
{
    [Fact]
    public async Task OnResumeAsync_SweepsPendingOnboarding_OnEveryForeground()
    {
        var updates = new FakeDeviceUpdatesClient();
        var a = new FakeOnboardingHandler("a");
        var b = new FakeOnboardingHandler("b");
        var registry = new OnboardingHandlerRegistry([a, b]);
        var manager = new AppLifecycleManager(updates, registry, new RecordingWatchdog(), new FakeSettingsService(), new FakeSessionService(), new FakeBabyMonitorActivity());

        await manager.OnResumeAsync();

        a.ResumePendingCallCount.Should().Be(1, "a kill in the metadata→complete window must be retried on foreground");
        b.ResumePendingCallCount.Should().Be(1, "the sweep asks every handler, not just the Matter handler");
    }

    [Fact]
    public async Task OnResumeAsync_WhenResumeSweepThrows_DoesNotThrow()
    {
        var updates = new FakeDeviceUpdatesClient();
        var manager = new AppLifecycleManager(updates, new ThrowingRegistry(), new RecordingWatchdog(), new FakeSettingsService(), new FakeSessionService(), new FakeBabyMonitorActivity());

        var act = async () => await manager.OnResumeAsync();

        await act.Should().NotThrowAsync("a failed resume sweep must never crash app startup/resume (best-effort)");
    }

    [Fact]
    public async Task OnResumeAsync_TellsTheExternalSignInWatchdogTheAppCameBack()
    {
        var watchdog = new RecordingWatchdog();
        var manager = new AppLifecycleManager(new FakeDeviceUpdatesClient(), new OnboardingHandlerRegistry([]), watchdog, new FakeSettingsService(), new FakeSessionService(), new FakeBabyMonitorActivity());

        await manager.OnResumeAsync();

        watchdog.Resumes.Should().Be(1);
    }

    [Fact]
    public async Task OnResumeAsync_TellsTheWatchdog_EvenWhenTheOnboardingSweepThrows()
    {
        var watchdog = new RecordingWatchdog();
        var manager = new AppLifecycleManager(new FakeDeviceUpdatesClient(), new ThrowingRegistry(), watchdog, new FakeSettingsService(), new FakeSessionService(), new FakeBabyMonitorActivity());

        await manager.OnResumeAsync();

        watchdog.Resumes.Should().Be(1);
    }

    [Fact]
    public async Task OnSuspendAsync_ByDefault_HangsUpTheHub()
    {
        var updates = new FakeDeviceUpdatesClient();
        var manager = NewManager(updates, new FakeSettingsService());

        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(1, "with the preference off the app still hangs up when backgrounded");
    }

    [Fact]
    public async Task OnSuspendAsync_WhenNotifyWhenClosedIsOn_KeepsTheHubConnected()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var manager = NewManager(updates, settings);

        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(0, "the connection IS the delivery path — stopping it is what silences the phone");
    }

    [Fact]
    public async Task OnSuspendAsync_WhenThePreferenceCannotBeRead_HangsUpAnyway()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService { FailNotifyWhenClosedRead = true };
        var manager = NewManager(updates, settings);

        var act = async () => await manager.OnSuspendAsync();

        await act.Should().NotThrowAsync("a suspend path that throws would crash the async-void lifecycle caller");
        updates.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task OnResumeAsync_AfterKeepingTheHub_StillReconnects()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var manager = NewManager(updates, settings);

        await manager.OnSuspendAsync();
        await manager.OnResumeAsync();

        updates.StartCalls.Should().Be(1, "a connection frozen to death while backgrounded is indistinguishable from a live one here");
    }

    [Fact]
    public async Task OnSuspendAsync_ReadsThePreferenceEveryTime_SoAMidSessionChangeTakesEffect()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        var manager = NewManager(updates, settings);

        await manager.OnSuspendAsync();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(1, "only the first suspend ran under the old preference; a cached read would stop twice");
    }

    [Fact]
    public async Task OnSuspendAsync_WhenSignedOut_HangsUpEvenWithTheSwitchOn()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var signedOut = new FakeSessionService { CurrentUser = null, IsAuthenticated = false };

        var manager = NewManager(updates, settings, signedOut);
        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task OnSuspendAsync_WhenNotifyWhenClosedIsOn_MutesTheDeviceStream()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);

        await NewManager(updates, settings).OnSuspendAsync();

        updates.VisibilityChanges.Should().Equal(false);
        updates.StopCalls.Should().Be(0);
    }

    [Fact]
    public async Task OnSuspendAsync_WhenHangingUp_StillMarksTheAppHidden()
    {
        var updates = new FakeDeviceUpdatesClient();

        await NewManager(updates, new FakeSettingsService()).OnSuspendAsync();

        updates.VisibilityChanges.Should().Equal([false],
            "the controls panel may restart the hub in the background, and it must then start muted unless it holds it");
    }

    [Fact]
    public async Task OnResumeAsync_MarksTheAppVisibleSoTheStreamFlowsAndResyncs()
    {
        var updates = new FakeDeviceUpdatesClient();
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var manager = NewManager(updates, settings);

        await manager.OnSuspendAsync();
        await manager.OnResumeAsync();

        updates.VisibilityChanges.Should().Equal(false, true);
    }

    [Fact]
    public async Task A_suspend_that_finishes_after_a_quick_resume_leaves_the_app_visible()
    {
        var updates = new FakeDeviceUpdatesClient();
        var closing = new TaskCompletionSource();
        updates.StopBlocker = closing.Task;
        var manager = NewManager(updates, new FakeSettingsService());

        var suspend = manager.OnSuspendAsync();
        var resume = manager.OnResumeAsync();
        closing.SetResult();
        await Task.WhenAll(suspend, resume);

        updates.VisibilityChanges.Should().EndWith(true);
        updates.IsConnected.Should().BeTrue(
            "the resume's start saw the closing connection as live and did nothing; the late stop must not win");
    }

    [Fact]
    public async Task A_late_stop_does_not_restart_when_the_app_was_suspended_again()
    {
        var updates = new FakeDeviceUpdatesClient();
        var closing = new TaskCompletionSource();
        updates.StopBlocker = closing.Task;
        var manager = NewManager(updates, new FakeSettingsService());

        var firstSuspend = manager.OnSuspendAsync();
        var resume = manager.OnResumeAsync();
        var secondSuspend = manager.OnSuspendAsync();
        closing.SetResult();
        await Task.WhenAll(firstSuspend, resume, secondSuspend);

        updates.IsConnected.Should().BeFalse("the latest entry was a suspend with the switch off");
        updates.VisibilityChanges.Should().EndWith(false);
    }

    [Fact]
    public async Task A_late_stop_does_not_disconnect_a_later_suspend_that_keeps_the_hub()
    {
        var updates = new FakeDeviceUpdatesClient();
        var closing = new TaskCompletionSource();
        updates.StopBlocker = closing.Task;
        var settings = new FakeSettingsService();
        var manager = NewManager(updates, settings);

        var firstSuspend = manager.OnSuspendAsync();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var resume = manager.OnResumeAsync();
        var secondSuspend = manager.OnSuspendAsync();
        closing.SetResult();
        await Task.WhenAll(firstSuspend, resume, secondSuspend);

        updates.IsConnected.Should().BeTrue("the user turned the switch on and backgrounded the app; the connection is the delivery path");
    }

    [Fact]
    public async Task OnSuspendAsync_WithALiveBabyMonitorSession_KeepsTheHubEvenWithNotifyWhenClosedOff()
    {
        var updates = new FakeDeviceUpdatesClient();
        var monitor = new FakeBabyMonitorActivity { HasLiveSessions = true };
        var manager = NewManager(updates, new FakeSettingsService(), babyMonitor: monitor);

        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(0, "the monitor's messages ride the hub, so hanging up would silence them");
    }

    [Fact]
    public async Task OnSuspendAsync_WithALiveBabyMonitorSessionWhileSignedOut_HangsUp()
    {
        var updates = new FakeDeviceUpdatesClient();
        var monitor = new FakeBabyMonitorActivity { HasLiveSessions = true };
        var manager = NewManager(updates, new FakeSettingsService(), new FakeSessionService { IsAuthenticated = false }, monitor);

        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(1, "a signed-out hub cannot authenticate; the monitor's heartbeats are plain HTTP and carry on");
    }

    [Fact]
    public async Task OnSuspendAsync_WithoutALiveBabyMonitorSession_StillHangsUp()
    {
        var updates = new FakeDeviceUpdatesClient();
        var manager = NewManager(updates, new FakeSettingsService(), babyMonitor: new FakeBabyMonitorActivity());

        await manager.OnSuspendAsync();

        updates.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task Visibility_is_announced_on_suspend_and_on_resume_before_the_hub_is_touched()
    {
        var updates = new FakeDeviceUpdatesClient();
        var manager = NewManager(updates, new FakeSettingsService());
        var seen = new List<(bool Visible, int HubVisibilityCalls)>();
        manager.VisibilityChanged += visible => seen.Add((visible, updates.VisibilityChanges.Count));
        manager.IsVisible.Should().BeTrue("a process starts in the foreground");

        await manager.OnSuspendAsync();
        manager.IsVisible.Should().BeFalse();
        await manager.OnResumeAsync();
        manager.IsVisible.Should().BeTrue();

        seen.Should().Equal((false, 0), (true, 1));
    }

    [Fact]
    public async Task A_visibility_subscriber_that_throws_does_not_stop_the_hub_being_told()
    {
        var updates = new FakeDeviceUpdatesClient();
        var manager = NewManager(updates, new FakeSettingsService());
        manager.VisibilityChanged += _ => throw new InvalidOperationException("subscriber bug");

        await manager.OnSuspendAsync();

        updates.VisibilityChanges.Should().Equal(false);
    }

    [Fact]
    public async Task A_resume_overtaken_by_a_suspend_does_not_start_the_hub()
    {
        var updates = new FakeDeviceUpdatesClient();
        var sweep = new TaskCompletionSource();
        var manager = new AppLifecycleManager(updates, new BlockingRegistry(sweep.Task), new RecordingWatchdog(),
            new FakeSettingsService(), new FakeSessionService(), new FakeBabyMonitorActivity());
        await manager.OnSuspendAsync();

        var resume = manager.OnResumeAsync();
        var suspend = manager.OnSuspendAsync();
        sweep.SetResult();
        await Task.WhenAll(resume, suspend);

        updates.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task A_suspend_overtaken_by_a_resume_does_not_hang_up_the_hub()
    {
        var updates = new FakeDeviceUpdatesClient();
        var reading = new TaskCompletionSource();
        var settings = new FakeSettingsService();
        var manager = NewManager(updates, settings);
        await manager.OnSuspendAsync();
        await manager.OnResumeAsync();

        settings.NotifyWhenClosedReadBlocker = reading.Task;
        var suspend = manager.OnSuspendAsync();
        await manager.OnResumeAsync();
        reading.SetResult();
        await suspend;

        updates.IsConnected.Should().BeTrue();
    }

    private static AppLifecycleManager NewManager(
        FakeDeviceUpdatesClient updates, FakeSettingsService settings, FakeSessionService? session = null,
        FakeBabyMonitorActivity? babyMonitor = null) =>
        new(updates, new OnboardingHandlerRegistry([]), new RecordingWatchdog(), settings,
            session ?? new FakeSessionService(), babyMonitor ?? new FakeBabyMonitorActivity());

    private sealed class RecordingWatchdog : IExternalSignInWatchdog
    {
        public int Resumes { get; private set; }

        public void OnAppResumed() => Resumes++;
    }

    private sealed class BlockingRegistry(Task sweep) : IOnboardingHandlerRegistry
    {
        public IOnboardingHandler? Resolve(string kind) => null;

        public Task ResumeAllPendingAsync(CancellationToken ct = default) => sweep;
    }

    private sealed class ThrowingRegistry : IOnboardingHandlerRegistry
    {
        public IOnboardingHandler? Resolve(string kind) => null;

        public Task ResumeAllPendingAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("resume sweep failed");
    }
}
