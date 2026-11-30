using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ScreenLockTests
{
    public enum LockPath
    {
        ColdStart,
        Resume,
    }

    public enum HeldIntents
    {
        Delivered,
        Held,
        Dropped,
    }

    [Theory]
    [InlineData(LockPath.ColdStart, BiometricAuthenticationOutcome.Authenticated, ScreenLockState.Unlocked, HeldIntents.Delivered, false, false, 0)]
    [InlineData(LockPath.ColdStart, BiometricAuthenticationOutcome.Unavailable, ScreenLockState.Unlocked, HeldIntents.Delivered, false, false, 0)]
    [InlineData(LockPath.ColdStart, BiometricAuthenticationOutcome.Denied, ScreenLockState.Unlocked, HeldIntents.Delivered, true, false, 0)]
    [InlineData(LockPath.ColdStart, BiometricAuthenticationOutcome.Interrupted, ScreenLockState.Locked, HeldIntents.Held, false, true, 0)]
    [InlineData(LockPath.ColdStart, BiometricAuthenticationOutcome.Dismissed, ScreenLockState.Locked, HeldIntents.Held, false, true, 1)]
    [InlineData(LockPath.Resume, BiometricAuthenticationOutcome.Authenticated, ScreenLockState.Unlocked, HeldIntents.Delivered, false, false, 0)]
    [InlineData(LockPath.Resume, BiometricAuthenticationOutcome.Unavailable, ScreenLockState.Unlocked, HeldIntents.Delivered, false, false, 0)]
    [InlineData(LockPath.Resume, BiometricAuthenticationOutcome.Denied, ScreenLockState.Unlocked, HeldIntents.Delivered, true, false, 0)]
    [InlineData(LockPath.Resume, BiometricAuthenticationOutcome.Interrupted, ScreenLockState.Locked, HeldIntents.Held, false, true, 0)]
    [InlineData(LockPath.Resume, BiometricAuthenticationOutcome.Dismissed, ScreenLockState.Locked, HeldIntents.Held, false, true, 1)]
    public void Each_prompt_outcome_leaves_one_lock_state_on_both_paths(
        LockPath path,
        BiometricAuthenticationOutcome outcome,
        ScreenLockState state,
        HeldIntents intents,
        bool signedOut,
        bool coverVisible,
        int movedToBackground)
    {
        var rig = new Rig();
        var held = rig.Run(path, outcome);

        rig.Lock.State.Should().Be(state);
        Classify(held).Should().Be(intents);
        rig.Session.IsAuthenticated.Should().Be(!signedOut);
        rig.Surface.CoverVisible.Should().Be(coverVisible);
        rig.Surface.Backgrounded.Should().Be(movedToBackground);
        rig.Surface.Asks.Should().Be(coverVisible ? 1 : 0, "a lock still standing after the prompt offers Unlock and Sign out");
        if (!coverVisible)
        {
            rig.Surface.StateWhenCoverRemoved.Should().Be(ScreenLockState.Locked, "the cover goes before held screens open");
        }
    }

    [Theory]
    [InlineData(LockPath.ColdStart)]
    [InlineData(LockPath.Resume)]
    public void Unlock_on_the_cover_asks_again_and_a_fingerprint_then_opens(LockPath path)
    {
        var rig = new Rig();
        rig.Surface.Choices.Enqueue(BiometricLockChoice.Unlock);
        var held = rig.Run(path, BiometricAuthenticationOutcome.Interrupted, BiometricAuthenticationOutcome.Authenticated);

        rig.Lock.State.Should().Be(ScreenLockState.Unlocked);
        Classify(held).Should().Be(HeldIntents.Delivered);
        rig.Session.IsAuthenticated.Should().BeTrue();
        rig.Surface.CoverVisible.Should().BeFalse();
    }

    [Theory]
    [InlineData(LockPath.ColdStart)]
    [InlineData(LockPath.Resume)]
    public void Sign_out_on_the_cover_signs_out_and_opens(LockPath path)
    {
        var rig = new Rig();
        rig.Surface.Choices.Enqueue(BiometricLockChoice.SignOut);
        var held = rig.Run(path, BiometricAuthenticationOutcome.Dismissed);

        rig.Lock.State.Should().Be(ScreenLockState.Unlocked);
        Classify(held).Should().Be(HeldIntents.Delivered);
        rig.Session.LogoutCalls.Should().Be(1);
        rig.Surface.CoverVisible.Should().BeFalse();
    }

    [Theory]
    [InlineData(LockPath.ColdStart)]
    [InlineData(LockPath.Resume)]
    public void A_closed_page_drops_its_held_screens_and_ignores_a_late_answer(LockPath path)
    {
        var rig = new Rig();
        var held = rig.Run(path, BiometricAuthenticationOutcome.Interrupted);

        rig.Lock.Close();
        rig.Surface.PendingAsk!.SetResult(BiometricLockChoice.SignOut);

        rig.Lock.State.Should().Be(ScreenLockState.Closed);
        Classify(held).Should().Be(HeldIntents.Dropped);
        Classify(rig.Lock.WhenUnlockedAsync()).Should().Be(HeldIntents.Dropped);
        rig.Session.LogoutCalls.Should().Be(0);
        rig.Surface.CoverVisible.Should().BeTrue();
    }

    [Theory]
    [InlineData(LockPath.ColdStart)]
    [InlineData(LockPath.Resume)]
    public void A_session_that_ends_while_locked_opens_the_held_screens_and_ignores_a_late_answer(LockPath path)
    {
        var rig = new Rig();
        var held = rig.Run(path, BiometricAuthenticationOutcome.Interrupted);
        var prompts = rig.Surface.Prompts;

        rig.Session.IsAuthenticated = false;
        rig.Lock.SessionEnded();
        rig.Surface.Outcomes.Enqueue(BiometricAuthenticationOutcome.Authenticated);
        rig.Surface.PendingAsk!.SetResult(BiometricLockChoice.Unlock);

        rig.Lock.State.Should().Be(ScreenLockState.Unlocked);
        Classify(held).Should().Be(HeldIntents.Delivered);
        rig.Surface.Prompts.Should().Be(prompts, "the abandoned flow must not prompt again");
    }

    [Theory]
    [InlineData(LockPath.ColdStart, false, true, true)]
    [InlineData(LockPath.ColdStart, true, false, true)]
    [InlineData(LockPath.ColdStart, true, true, false)]
    [InlineData(LockPath.Resume, false, true, true)]
    [InlineData(LockPath.Resume, true, false, true)]
    public void No_prompt_is_needed_without_the_setting_a_sensor_or_a_session(
        LockPath path,
        bool settingOn,
        bool sensorAvailable,
        bool signedIn)
    {
        var rig = new Rig();
        rig.Session.IsAuthenticated = signedIn;
        rig.Authenticator.IsAvailable = sensorAvailable;

        Task<bool> held;
        if (path == LockPath.ColdStart)
        {
            rig.Settings.SetBiometricUnlockEnabledAsync(settingOn);
            held = rig.Lock.WhenUnlockedAsync();
            _ = rig.Lock.UnlockOnStartAsync();
        }
        else
        {
            rig.Settings.SetBiometricUnlockEnabledAsync(false);
            _ = rig.Lock.UnlockOnStartAsync();
            rig.Settings.SetBiometricUnlockEnabledAsync(settingOn);
            _ = rig.Lock.RelockAsync();
            held = rig.Lock.WhenUnlockedAsync();
        }

        rig.Lock.State.Should().Be(ScreenLockState.Unlocked);
        Classify(held).Should().Be(HeldIntents.Delivered);
        rig.Surface.CoversShown.Should().Be(0);
        rig.Surface.Prompts.Should().Be(0);
    }

    [Fact]
    public void A_page_starts_locked_so_screens_wait_before_the_session_is_known()
    {
        var rig = new Rig();

        rig.Lock.State.Should().Be(ScreenLockState.Locked);
        Classify(rig.Lock.WhenUnlockedAsync()).Should().Be(HeldIntents.Held);
    }

    [Fact]
    public void A_relock_while_already_locked_adds_no_second_cover()
    {
        var rig = new Rig();
        rig.Run(LockPath.Resume, BiometricAuthenticationOutcome.Interrupted);

        _ = rig.Lock.RelockAsync();

        rig.Surface.CoversShown.Should().Be(2, "one cover for the cold start, one for the resume");
        rig.Surface.Prompts.Should().Be(2);
    }

    [Fact]
    public void A_relock_without_a_session_stays_unlocked()
    {
        var rig = new Rig();
        rig.Run(LockPath.ColdStart, BiometricAuthenticationOutcome.Denied);

        _ = rig.Lock.RelockAsync();

        rig.Lock.State.Should().Be(ScreenLockState.Unlocked);
        rig.Surface.CoversShown.Should().Be(1);
    }

    private static HeldIntents Classify(Task<bool> held) =>
        !held.IsCompleted ? HeldIntents.Held : held.Result ? HeldIntents.Delivered : HeldIntents.Dropped;

    private sealed class Rig
    {
        public Rig()
        {
            Settings.SetBiometricUnlockEnabledAsync(true);
            Lock = new ScreenLock(Surface, Session, Settings, Authenticator);
            Surface.Lock = Lock;
        }

        public FakeLockSurface Surface { get; } = new();

        public FakeSessionService Session { get; } = new() { IsAuthenticated = true };

        public FakeSettingsService Settings { get; } = new();

        public FakeBiometricAuthenticator Authenticator { get; } = new() { IsAvailable = true };

        public ScreenLock Lock { get; }

        public Task<bool> Run(LockPath path, params BiometricAuthenticationOutcome[] outcomes)
        {
            if (path == LockPath.Resume)
            {
                Surface.Outcomes.Enqueue(BiometricAuthenticationOutcome.Authenticated);
                _ = Lock.UnlockOnStartAsync();
            }

            foreach (var outcome in outcomes)
            {
                Surface.Outcomes.Enqueue(outcome);
            }

            if (path == LockPath.ColdStart)
            {
                var held = Lock.WhenUnlockedAsync();
                _ = Lock.UnlockOnStartAsync();
                return held;
            }

            _ = Lock.RelockAsync();
            return Lock.WhenUnlockedAsync();
        }
    }

    private sealed class FakeLockSurface : IScreenLockSurface
    {
        public ScreenLock? Lock { get; set; }

        public Queue<BiometricAuthenticationOutcome> Outcomes { get; } = new();

        public Queue<BiometricLockChoice> Choices { get; } = new();

        public TaskCompletionSource<BiometricLockChoice>? PendingAsk { get; private set; }

        public int CoversShown { get; private set; }

        public int CoversRemoved { get; private set; }

        public bool CoverVisible => CoversShown > CoversRemoved;

        public ScreenLockState? StateWhenCoverRemoved { get; private set; }

        public int Prompts { get; private set; }

        public int Asks { get; private set; }

        public int Backgrounded { get; private set; }

        public Task ShowCoverAsync()
        {
            CoversShown++;
            return Task.CompletedTask;
        }

        public Task RemoveCoverAsync()
        {
            CoversRemoved++;
            StateWhenCoverRemoved = Lock!.State;
            return Task.CompletedTask;
        }

        public Task<BiometricAuthenticationOutcome> PromptInForegroundAsync()
        {
            Prompts++;
            return Outcomes.Count > 0
                ? Task.FromResult(Outcomes.Dequeue())
                : new TaskCompletionSource<BiometricAuthenticationOutcome>().Task;
        }

        public Task<BiometricLockChoice> AskAsync()
        {
            Asks++;
            if (Choices.Count > 0)
            {
                return Task.FromResult(Choices.Dequeue());
            }

            PendingAsk = new TaskCompletionSource<BiometricLockChoice>();
            return PendingAsk.Task;
        }

        public void MoveToBackground() => Backgrounded++;
    }
}
