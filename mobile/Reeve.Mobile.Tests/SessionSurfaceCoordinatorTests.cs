using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class SessionSurfaceCoordinatorTests
{
    [Fact]
    public async Task SignOutEvent_InvokesEverySurfaceExactlyOnce()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal("Sign in to Reeve", harness.Shortcuts.DisablePinnedMessage);

        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(1, harness.Tiles.RelabelCalls);

        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);

        Assert.Null(harness.SheetTarget.PendingChannelIndex);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);

        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);

        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);

        Assert.Equal(0, harness.Scheduler.ScheduleCalls);
    }

    [Fact]
    public async Task SignOutEvent_TakesTheShortcutScrubFromTheCoreSignedOutPlan()
    {
        var plan = DynamicShortcutPlan.SignedOut();
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.True(plan.RemoveAll);
        Assert.True(plan.DisablePinned);
        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(plan.DisabledMessage, harness.Shortcuts.DisablePinnedMessage);
        Assert.Equal(DynamicShortcutPlan.SignedOutDisabledMessage, harness.Shortcuts.DisablePinnedMessage);
    }

    [Fact]
    public async Task SignOutEvent_SweepsTheParkedTwoFactorEnrollment()
    {
        var harness = new Harness();
        harness.EnrollmentCarrier.Begin(
            "KRSXG5CTMVRXEZLUKB",
            "otpauth://totp/Reeve:alex%40example.com?secret=KRSXG5CTMVRXEZLUKB&issuer=Reeve",
            ["A1B2C-D3E4F", "G5H6J-K7L8M"]);
        harness.EnrollmentCarrier.AcknowledgeBackupCodes();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.False(harness.EnrollmentCarrier.IsPending);
        Assert.Null(harness.EnrollmentCarrier.Secret);
        Assert.Null(harness.EnrollmentCarrier.OtpAuthUri);
        Assert.Empty(harness.EnrollmentCarrier.BackupCodes);
        Assert.False(harness.EnrollmentCarrier.BackupCodesAcknowledged);
    }

    [Fact]
    public async Task SignOutEvent_SweepsTheParkedPasskeyRecoveryCodes()
    {
        var harness = new Harness();
        harness.PasskeyCodeCarrier.Present(["A1B2C-D3E4F", "G5H6J-K7L8M"]);
        harness.PasskeyCodeCarrier.Acknowledge();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.False(harness.PasskeyCodeCarrier.IsPending);
        Assert.Empty(harness.PasskeyCodeCarrier.BackupCodes);
        Assert.False(harness.PasskeyCodeCarrier.Acknowledged);
    }

    [Fact]
    public async Task SignOutEvent_DropsTheQueuedLocationFixesOfTheSignedOutUser()
    {
        var harness = new Harness();
        await harness.QueueUnsentLocationFixAsync();
        var coordinator = harness.Create();

        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;
        Assert.Equal(1, harness.LocationReporter.PendingReportCount);

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(0, harness.LocationReporter.PendingReportCount);
    }

    [Fact]
    public async Task SignOutEvent_ForgetsWhichMessagesTheSignedOutUserHasSeen()
    {
        var harness = new Harness();
        var cursor = new NotificationCursor(Guid.NewGuid(), 7, [6, 7]);
        harness.NotificationCursors.Save(cursor);
        var coordinator = harness.Create();

        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;
        Assert.Same(cursor, harness.NotificationCursors.Load());

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Null(harness.NotificationCursors.Load());
    }

    [Fact]
    public async Task ARaiseThatProvesNoTeardown_LeavesTheParkedTwoFactorEnrollmentAlone()
    {
        var harness = new Harness();
        harness.EnrollmentCarrier.Begin(
            "KRSXG5CTMVRXEZLUKB",
            "otpauth://totp/Reeve:alex%40example.com?secret=KRSXG5CTMVRXEZLUKB&issuer=Reeve",
            ["A1B2C-D3E4F", "G5H6J-K7L8M"]);
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F\nG5H6J-K7L8M");
        var coordinator = harness.Create();

        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;
        harness.Session.RaiseBareEventWhileUnauthenticated();
        await coordinator.Completion;

        Assert.True(harness.EnrollmentCarrier.IsPending);
        Assert.Equal(2, harness.EnrollmentCarrier.BackupCodes.Count);

        Assert.Equal(0, harness.Clipboard.ClearCalls);
        Assert.Equal(SensitiveClipScrub.TwoFactorClipLabel, harness.Clipboard.CurrentClipLabel);
    }

    [Fact]
    public async Task SignOutEvent_ClearsTheBackupCodesOffTheSystemClipboard()
    {
        var harness = new Harness();
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F\nG5H6J-K7L8M");
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Clipboard.ClearCalls);
        Assert.Null(harness.Clipboard.CurrentClipLabel);
        Assert.Null(harness.Clipboard.CurrentClipText);
    }

    [Fact]
    public async Task SignOutEvent_LeavesAClipTheUserCopiedInAnotherAppAlone()
    {
        var harness = new Harness();
        harness.Clipboard.Copy("Chrome", "https://example.com/a-page-they-were-reading");
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(0, harness.Clipboard.ClearCalls);
        Assert.Equal("Chrome", harness.Clipboard.CurrentClipLabel);
        Assert.Equal("https://example.com/a-page-they-were-reading", harness.Clipboard.CurrentClipText);

        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task SignOutEvent_ClearsTheClipboardAheadOfEveryAwaitedSurface()
    {
        var harness = new Harness();
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F\nG5H6J-K7L8M");
        harness.EnrollmentCarrier.Begin(
            "KRSXG5CTMVRXEZLUKB",
            "otpauth://totp/Reeve:alex%40example.com?secret=KRSXG5CTMVRXEZLUKB&issuer=Reeve",
            ["A1B2C-D3E4F", "G5H6J-K7L8M"]);
        harness.Shortcuts.HangRemoveAll = new TaskCompletionSource();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await harness.Shortcuts.RemoveAllEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, harness.Clipboard.ClearCalls);
        Assert.Null(harness.Clipboard.CurrentClipText);
        Assert.False(harness.EnrollmentCarrier.IsPending);

        harness.Shortcuts.HangRemoveAll.SetResult();
        await coordinator.Completion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SignOutEvent_WithAThrowingClipboard_IsLoggedAndDoesNotFaultTheScrub()
    {
        var harness = new Harness();
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F");
        harness.Clipboard.ThrowOnClear = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Clipboard.ClearCalls);
        Assert.Contains(harness.Log, line => line.Contains("clipboard", StringComparison.OrdinalIgnoreCase)
            && line.Contains("failed", StringComparison.Ordinal));
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
    }

    [Fact]
    public async Task SignOutEvent_WithAClipboardThatRefusesTheRead_WipesNothingAndStillFinishesTheScrub()
    {
        var harness = new Harness();
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F");
        harness.Clipboard.ThrowOnRead = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(0, harness.Clipboard.ClearCalls);
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task SignOutEvent_WithNoClipboardRegistered_LogsAndStillRunsTheOtherSurfaces()
    {
        var harness = new Harness { OmitClipboard = true };
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Contains(harness.Log, line => line.Contains("clipboard", StringComparison.OrdinalIgnoreCase)
            && line.Contains("not registered", StringComparison.Ordinal));
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task SignInEvent_DoesNotTouchTheClipboard()
    {
        var harness = new Harness();
        harness.Clipboard.Copy(SensitiveClipScrub.TwoFactorClipLabel, "A1B2C-D3E4F");
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;

        Assert.Equal(0, harness.Clipboard.ClearCalls);
        Assert.Equal("A1B2C-D3E4F", harness.Clipboard.CurrentClipText);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Chrome", false)]
    [InlineData("Reeve server address", false)]
    [InlineData("reeve two-factor setup", false)]
    [InlineData("Reeve two-factor setup", true)]
    public void SensitiveClipScrub_ClearsOnlyAClipThisAppWroteItself(string? label, bool expected)
    {
        Assert.Equal(expected, SensitiveClipScrub.ShouldClearAtSignOut(label));

    }

    [Fact]
    public void SensitiveClipScrub_DoesNotClaimEveryClipWithReeveInItsLabel()
    {
        Assert.False(SensitiveClipScrub.ShouldClearAtSignOut("Reeve"));
        Assert.False(SensitiveClipScrub.ShouldClearAtSignOut("Reeve two-factor setup "));
        Assert.False(SensitiveClipScrub.ShouldClearAtSignOut(
            SensitiveClipScrub.TwoFactorClipLabel + " (copied earlier)"));
    }

    [Fact]
    public async Task SignOutEvent_PurgesTheOnDiskOfflineCache()
    {
        var harness = new Harness();
        var frontDoorLock = Guid.NewGuid();
        await harness.OfflineCache.SaveDashboardAsync(new DashboardSnapshot(
            Rooms: [],
            Devices: [TestData.CreateTypedDeviceSummary(frontDoorLock, null, null, null, null)],
            CapturedAtUtc: DateTimeOffset.UtcNow));
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
        Assert.Null(await harness.OfflineCache.LoadDashboardAsync());
        Assert.Empty(harness.OfflineCache.Devices);
    }

    [Fact]
    public async Task SignOutEvent_ForgetsEveryRememberedCameraStill()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.CameraStills.ClearCalls);
    }

    [Fact]
    public async Task SignInEvent_KeepsTheCameraStills()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(0, harness.CameraStills.ClearCalls);
    }

    [Fact]
    public async Task AfterTheScrub_AnOfflineFavouritesReadHasNoPreviousSessionDevicesToIntersectAgainst()
    {
        var harness = new Harness();
        var frontDoorLock = Guid.NewGuid();
        await harness.OfflineCache.SaveDashboardAsync(new DashboardSnapshot(
            Rooms: [],
            Devices: [TestData.CreateTypedDeviceSummary(frontDoorLock, null, null, null, null)],
            CapturedAtUtc: DateTimeOffset.UtcNow));
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        var cachedDevices = (await harness.OfflineCache.LoadDashboardAsync())?.Devices.ToArray() ?? [];
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [frontDoorLock],
            accessibleDevices: cachedDevices,
            isFromOfflineCache: true,
            DateTimeOffset.UtcNow);

        Assert.Empty(snapshot.Cells);
    }

    [Fact]
    public async Task SignOutEvent_WithNoOfflineCacheRegistered_LogsAndStillRunsTheOtherSurfaces()
    {
        var harness = new Harness { OmitOfflineCache = true };
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(0, harness.OfflineCache.ClearAllCalls);
        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Contains(harness.Log, line => line.Contains("offline cache", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignOutEvent_WithAThrowingOfflineCache_IsLoggedAndDoesNotFaultTheScrub()
    {
        var harness = new Harness();
        harness.OfflineCache.FailClearAll = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Contains(harness.Log, line => line.Contains("offline cache", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignInEvent_DoesNotPurgeTheOfflineCache()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(0, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task SignOutEvent_ClearsAPendingGangDeepLinkTarget()
    {
        var harness = new Harness();
        harness.SheetTarget.PendingChannelIndex = 3;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Null(harness.SheetTarget.PendingChannelIndex);
    }

    [Fact]
    public async Task SignOutThenADifferentUserSignsIn_UnmapsTheSceneSlotsSoTheNewUserInheritsNothing()
    {
        var harness = new Harness();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(userA);
        await coordinator.Completion;
        await harness.Settings.SetSceneSlotAsync(1, Guid.NewGuid());
        await harness.Settings.SetSceneSlotAsync(2, Guid.NewGuid());

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        harness.Session.RaiseSignedIn(userB);
        await coordinator.Completion;

        Assert.Null(await harness.Settings.GetSceneSlotAsync(1));
        Assert.Null(await harness.Settings.GetSceneSlotAsync(2));
        Assert.Null(await harness.Settings.GetSceneSlotAsync(3));

        var states = await harness.Slots.GetSlotStatesAsync();
        Assert.All(states, s => Assert.Equal(QuickSettingsSceneSlots.UnconfiguredLabel, s.Label));
        Assert.All(states, s => Assert.False(s.IsArmed));
    }

    [Fact]
    public async Task SignOutThenTheSameUserSignsInAgain_KeepsTheSceneSlotMapping()
    {
        var harness = new Harness();
        var user = Guid.NewGuid();
        var goodnight = Guid.NewGuid();
        var allOff = Guid.NewGuid();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(user);
        await coordinator.Completion;
        await harness.Settings.SetSceneSlotAsync(1, goodnight);
        await harness.Settings.SetSceneSlotAsync(3, allOff);

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;
        Assert.Equal(0, harness.Settings.SceneSlotClears);

        harness.Session.RaiseSignedIn(user);
        await coordinator.Completion;

        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(goodnight, await harness.Settings.GetSceneSlotAsync(1));
        Assert.Equal(allOff, await harness.Settings.GetSceneSlotAsync(3));

        harness.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
        [
            RunnableScene(goodnight, "Goodnight"),
            RunnableScene(allOff, "All off"),
        ]);
        var states = await harness.Slots.GetSlotStatesAsync();
        Assert.Equal("Goodnight", states[0].Label);
        Assert.Equal(TileState.Inactive, states[0].TileState);
        Assert.Equal("All off", states[2].Label);
    }

    [Fact]
    public async Task SignOutEvent_DisarmsButKeepsTheMapping_ForTheSameUser()
    {
        var harness = new Harness();
        var user = Guid.NewGuid();
        var scene = Guid.NewGuid();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(user);
        await coordinator.Completion;
        await harness.Settings.SetSceneSlotAsync(2, scene);

        harness.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
            [RunnableScene(scene, "Goodnight")]);
        Assert.Equal(SceneSlotArmOutcome.Armed, await harness.Slots.ArmAsync(2));

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.False(harness.Slots.IsArmed(2));
        Assert.Null(harness.Slots.Confirm(2));
        Assert.Equal(scene, await harness.Settings.GetSceneSlotAsync(2));
    }

    [Fact]
    public async Task SignInEvent_ReEnablesTheLiveDeviceControlsSubscription()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(0, harness.ControlsPublisher.PublishSignedInCalls);

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.ControlsPublisher.PublishSignedInCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
    }

    [Fact]
    public async Task SignOutEvent_DisarmsAndRelabelsWithoutDeletingTheMapping()
    {
        var harness = new Harness();
        await harness.Settings.SetSceneSlotAsync(1, Guid.NewGuid());
        await harness.Settings.SetSceneSlotAsync(3, Guid.NewGuid());
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(2, harness.Tiles.MappedSlotsAtRelabel);
        Assert.Equal(0, harness.Settings.SceneSlotClears);

        var states = await harness.Slots.GetSlotStatesAsync();
        Assert.All(states, s => Assert.Equal(QuickSettingsSceneSlots.SignedOutLabel, s.Label));
    }

    [Fact]
    public async Task SignInAsADifferentUser_UnmapsTheSceneSlotsBeforeAnyPlateRenders()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;
        await harness.Settings.SetSceneSlotAsync(1, Guid.NewGuid());
        await harness.Settings.SetSceneSlotAsync(3, Guid.NewGuid());

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        harness.FavouritesWidget.MappedSlotCountProbe = () => QuickSettingsSceneSlots.SlotNumbers.Count(
            slot => harness.Settings.GetSceneSlotAsync(slot).GetAwaiter().GetResult() is not null);

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;

        Assert.Equal(1, harness.Settings.SceneSlotClears);
        Assert.Equal(0, harness.FavouritesWidget.MappedSlotsAtRefresh);
    }

    [Fact]
    public async Task WhileTheSignInTransitionIsStillDraining_TheIncomingUserCanNeitherReadNorArmTheDepartingUsersSlots()
    {
        var harness = new Harness();
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var frontDoor = Guid.NewGuid();
        var activated = new List<Guid>();
        harness.Api.ActivateSceneHandler = (id, _) =>
        {
            activated.Add(id);
            return Task.FromResult(new SceneActivationResult(1, []));
        };
        harness.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
            [RunnableScene(frontDoor, "Unlock front door")]);
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(userA);
        await coordinator.Completion;
        await harness.Settings.SetSceneSlotAsync(1, frontDoor);

        var parkedRender = new TaskCompletionSource();
        harness.FavouritesWidget.Hang = parkedRender;
        harness.Session.RaiseSignedOut();

        harness.Session.RaiseSignedIn(userB);
        Assert.True(harness.Session.IsAuthenticated);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(frontDoor, await harness.Settings.GetSceneSlotAsync(1));

        var states = await harness.Slots.GetSlotStatesAsync();
        Assert.All(states, s => Assert.Equal(QuickSettingsSceneSlots.UnconfiguredLabel, s.Label));
        Assert.All(states, s => Assert.False(s.IsArmed));

        Assert.Equal(SceneSlotArmOutcome.Refused, await harness.Slots.ArmAsync(1));
        Assert.Null(harness.Slots.Confirm(1));
        Assert.Empty(activated);

        parkedRender.SetResult();
        await coordinator.Completion;
        Assert.Equal(1, harness.Settings.SceneSlotClears);
        Assert.Null(await harness.Settings.GetSceneSlotAsync(1));
    }

    [Fact]
    public async Task SignOutEvent_DisarmsAnArmedSlot()
    {
        var harness = new Harness();
        var scene = Guid.NewGuid();
        await harness.Settings.SetSceneSlotAsync(2, scene);

        harness.Api.ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
            [RunnableScene(scene, "Goodnight")]);

        var coordinator = harness.Create();
        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(SceneSlotArmOutcome.Armed, await harness.Slots.ArmAsync(2));
        Assert.True(harness.Slots.IsArmed(2));

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.False(harness.Slots.IsArmed(2));
        Assert.Null(harness.Slots.Confirm(2));
    }

    [Fact]
    public async Task SignInAsADifferentUser_WithAThrowingSlotClear_StillRunsTheRemainingSurfaces()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;
        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        harness.Settings.FailSceneSlotClear = true;
        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;

        Assert.Equal(1, harness.Settings.SceneSlotClears);
        Assert.Equal(2, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(2, harness.Scheduler.ScheduleCalls);
        Assert.Equal(2, harness.ControlsPublisher.PublishSignedInCalls);
        Assert.Contains(harness.Log, line => line.Contains("quick settings slots", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignOutEvent_RaisedRepeatedly_ScrubsOnce()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        harness.Session.RaiseSignedOut();
        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
    }

    [Fact]
    public async Task SignInEvent_ReenablesPinnedShortcutsAndSchedulesWidgetRefreshOnce()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(0, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(0, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedInCalls);
        Assert.Equal(0, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(0, harness.Favourites.ClearCacheCalls);
    }

    [Fact]
    public async Task SignOutThenSignIn_RerendersBothWidgetPlatesForTheNewSession()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(2, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(2, harness.PresenceWidget.RefreshCalls);

        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
    }

    [Fact]
    public async Task SignInEvent_WithAThrowingWidget_StillRefreshesTheOtherAndPublishesSignedIn()
    {
        var harness = new Harness();
        harness.FavouritesWidget.Fail = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedInCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Contains(harness.Log, line => line.Contains("widget", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignInEvent_WithNoWidgetsRegistered_LogsAndStillPublishesSignedIn()
    {
        var session = new RecordingSessionService();
        var controls = new RecordingSignedOutControlsPublisher();
        var log = new List<string>();
        using var coordinator = new SessionSurfaceCoordinator(
            session,
            new RecordingBabyMonitorSessions(),
            new FakeCameraStills(),
            signedOutControlsPublisher: controls,
            log: log.Add);

        session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, controls.PublishSignedInCalls);
        Assert.Contains(log, line => line.Contains("widgets", StringComparison.OrdinalIgnoreCase)
            && line.Contains("not registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SignOutThenSignIn_DisablesThenReenablesThePinnedShortcuts()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(0, harness.Shortcuts.EnablePinnedCalls);

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
    }

    [Fact]
    public async Task SignInEvent_WithAThrowingShortcutSurface_StillSchedulesTheWidgetRefresh()
    {
        var harness = new Harness();
        harness.Shortcuts.FailEnablePinned = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Contains(harness.Log, line => line.Contains("shortcuts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignInEvent_WithUnregisteredShortcutSurface_LogsAndStillSchedulesTheWidgetRefresh()
    {
        var harness = new Harness { OmitShortcuts = true };
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(0, harness.Shortcuts.EnablePinnedCalls);
        Assert.Contains(harness.Log, line => line.Contains("shortcuts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignOutEvent_WithAThrowingDynamicShortcutRemoval_StillDisablesThePinnedShortcuts()
    {
        var harness = new Harness();
        harness.Shortcuts.FailRemoveAll = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal("Sign in to Reeve", harness.Shortcuts.DisablePinnedMessage);

        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Contains(harness.Log, line => line.Contains("shortcuts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_OnARehydratedSessionWithNoEvent_RunsTheSignInBranchOnce()
    {
        var harness = new Harness();
        harness.Session.RehydrateAuthenticatedWithoutEvent();
        var coordinator = harness.Create();

        Assert.Equal(0, harness.Scheduler.ScheduleCalls);

        await coordinator.EnsureCurrentStateAppliedAsync();

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_IsIdempotentAgainstTheEventPathInBothDirections()
    {
        var harness = new Harness();
        harness.Session.RehydrateAuthenticatedWithoutEvent();
        var coordinator = harness.Create();

        await coordinator.EnsureCurrentStateAppliedAsync();
        await coordinator.EnsureCurrentStateAppliedAsync();
        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);

        var second = new Harness();
        var other = second.Create();
        second.Session.RaiseSignedIn();
        await other.Completion;
        await other.EnsureCurrentStateAppliedAsync();

        Assert.Equal(1, second.Scheduler.ScheduleCalls);
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_OnASignedOutColdStart_ScrubsTheSurfaces()
    {
        var harness = new Harness();
        var scene = Guid.NewGuid();
        await harness.Settings.SetSceneSlotAsync(1, scene);
        var coordinator = harness.Create();

        await coordinator.EnsureCurrentStateAppliedAsync(allowScrub: true);

        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(0, harness.Scheduler.ScheduleCalls);

        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(scene, await harness.Settings.GetSceneSlotAsync(1));
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_OnAnUnreachableServerColdStart_ScrubsNothing()
    {
        var harness = new Harness();
        var slot1 = Guid.NewGuid();
        var slot3 = Guid.NewGuid();
        await harness.Settings.SetSceneSlotAsync(1, slot1);
        await harness.Settings.SetSceneSlotAsync(3, slot3);
        var coordinator = harness.Create();

        harness.Session.FailProbeKeepingTheCookieWithoutEvent();
        await coordinator.EnsureCurrentStateAppliedAsync();
        await coordinator.Completion;

        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(slot1, await harness.Settings.GetSceneSlotAsync(1));
        Assert.Equal(slot3, await harness.Settings.GetSceneSlotAsync(3));

        Assert.Equal(0, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(0, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(0, harness.Tiles.RelabelCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(0, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(0, harness.Favourites.ClearCacheCalls);
        Assert.Equal(0, harness.ControlsPublisher.PublishSignedOutCalls);

        Assert.Equal(0, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_OnAnUnreachableServerColdStart_StillScrubsOnTheLaterAuthoritativeTeardown()
    {
        var harness = new Harness();
        await harness.Settings.SetSceneSlotAsync(1, Guid.NewGuid());
        var coordinator = harness.Create();

        harness.Session.FailProbeKeepingTheCookieWithoutEvent();
        await coordinator.EnsureCurrentStateAppliedAsync();
        await coordinator.Completion;
        Assert.Equal(0, harness.Tiles.RelabelCalls);

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
    }

    [Fact]
    public async Task ColdStartOffTheLanThenOpeningTheLoginScreen_ScrubsNothing()
    {
        var harness = new Harness();
        var slot1 = Guid.NewGuid();
        await harness.Settings.SetSceneSlotAsync(1, slot1);
        await harness.OfflineCache.SaveDashboardAsync(new DashboardSnapshot(
            Rooms: [],
            Devices: [TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, null, null, null)],
            CapturedAtUtc: DateTimeOffset.UtcNow));
        var coordinator = harness.Create();

        harness.Session.FailProbeKeepingTheCookieWithoutEvent();
        await coordinator.EnsureCurrentStateAppliedAsync();
        await coordinator.Completion;

        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;

        Assert.Equal(0, harness.OfflineCache.ClearAllCalls);
        Assert.NotNull(await harness.OfflineCache.LoadDashboardAsync());
        Assert.Equal(0, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(0, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(0, harness.Tiles.RelabelCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.Favourites.ClearCacheCalls);
        Assert.Equal(0, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(0, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(0, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
        Assert.Equal(slot1, await harness.Settings.GetSceneSlotAsync(1));
    }

    [Fact]
    public async Task AfterANonTeardownUnauthenticatedRaise_TheAuthoritativeTeardownStillScrubsExactlyOnce()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.FailProbeKeepingTheCookieWithoutEvent();
        await coordinator.EnsureCurrentStateAppliedAsync();
        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;
        Assert.Equal(0, harness.Shortcuts.DisablePinnedCalls);

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task ABaseUrlChangeWhileSignedIn_AppliesTheSignInBranchAndNothingElse()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await coordinator.Completion;
        harness.Session.RaiseBaseUrlChangedWhileUnauthenticated();
        await coordinator.Completion;

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(0, harness.OfflineCache.ClearAllCalls);
    }

    [Fact]
    public async Task AnUnauthenticatedRaiseCarryingNoProvenance_ScrubsNothing()
    {
        var session = new RecordingSessionService();
        var log = new List<string>();
        using var coordinator = new SessionSurfaceCoordinator(session, new RecordingBabyMonitorSessions(), new FakeCameraStills(), log: log.Add);

        session.RaiseBareEventWhileUnauthenticated();
        await coordinator.Completion;

        Assert.Contains(log, line => line.Contains("without proving a teardown", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains("not registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_OnAnUnreachableServerColdStart_StillArmsTheWorkerWhenTheSessionRecovers()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.FailProbeKeepingTheCookieWithoutEvent();
        await coordinator.EnsureCurrentStateAppliedAsync();
        await coordinator.Completion;

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(0, harness.Scheduler.CancelCalls);
        Assert.Equal(0, harness.Settings.SceneSlotClears);
    }

    [Fact]
    public async Task EnsureCurrentStateApplied_AfterDispose_DoesNothing()
    {
        var harness = new Harness();
        harness.Session.RehydrateAuthenticatedWithoutEvent();
        var coordinator = harness.Create();

        coordinator.Dispose();
        await coordinator.EnsureCurrentStateAppliedAsync();

        Assert.Equal(0, harness.Scheduler.ScheduleCalls);
        Assert.Equal(0, harness.Shortcuts.EnablePinnedCalls);
    }

    [Fact]
    public async Task SignInThenSignOut_SchedulesThenCancelsAndScrubs()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn();
        await coordinator.Completion;
        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
    }

    [Fact]
    public async Task SignOutEvent_WithUnregisteredShortcutSurface_LogsAndStillRunsTheOtherFour()
    {
        var harness = new Harness { OmitShortcuts = true };
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Contains(harness.Log, line => line.Contains("shortcuts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignOutEvent_WithNoSurfacesRegisteredAtAll_IsAllLoggedNoOps()
    {
        var session = new RecordingSessionService();
        var log = new List<string>();
        using var coordinator = new SessionSurfaceCoordinator(session, new RecordingBabyMonitorSessions(), new FakeCameraStills(), log: log.Add);

        session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.All(log, line => Assert.Contains("not registered", line, StringComparison.Ordinal));
        foreach (var surface in new[] { "shortcuts", "quick settings", "widget", "scheduler", "sheet target", "favourites", "controls", "offline cache" })
        {
            Assert.Contains(log, line => line.Contains(surface, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task SignOutEvent_WithAThrowingSurface_StillRunsTheRemainingSurfaces()
    {
        var harness = new Harness();
        harness.Tiles.Fail = true;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Contains(harness.Log, line => line.Contains("tile", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Dispose_StopsReactingToTheSessionEvent()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        coordinator.Dispose();
        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Equal(0, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(0, harness.ControlsPublisher.PublishSignedOutCalls);
    }

    [Fact]
    public async Task SignInSurfaceThatNeverCompletes_DoesNotHoldTheNextSignOutScrub()
    {
        var harness = new Harness { SignInSurfaceTimeout = SurfaceBound };
        harness.Shortcuts.HangEnablePinned = new TaskCompletionSource();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        harness.Session.RaiseSignedOut();

        await harness.Clock.WhenOneShotAsync(SurfaceBound);
        harness.Clock.Advance(SurfaceBound);
        await coordinator.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.False(harness.Shortcuts.HangEnablePinned.Task.IsCompleted);

        Assert.Equal(1, harness.Shortcuts.RemoveAllCalls);
        Assert.Equal(1, harness.Shortcuts.DisablePinnedCalls);
        Assert.Equal(1, harness.Tiles.RelabelCalls);
        Assert.Equal(1, harness.Scheduler.CancelCalls);
        Assert.Equal(1, harness.Favourites.ClearCacheCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedOutCalls);
        Assert.Equal(1, harness.OfflineCache.ClearAllCalls);

        Assert.Contains(harness.Log, line => line.Contains("shortcuts", StringComparison.OrdinalIgnoreCase)
            && line.Contains("did not complete", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SignInWidgetThatNeverCompletes_IsAbandonedAndTheRemainingSurfacesStillRun()
    {
        var harness = new Harness { SignInSurfaceTimeout = SurfaceBound };
        harness.FavouritesWidget.Hang = new TaskCompletionSource();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await harness.Clock.WhenOneShotAsync(SurfaceBound);
        harness.Clock.Advance(SurfaceBound);
        await coordinator.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, harness.FavouritesWidget.RefreshCalls);
        Assert.Equal(1, harness.PresenceWidget.RefreshCalls);
        Assert.Equal(1, harness.ControlsPublisher.PublishSignedInCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);
    }

    [Fact]
    public async Task SignIn_ArmsThePeriodicWidgetWorkerBeforeTouchingTheNetworkBoundShortcutSurface()
    {
        var harness = new Harness { SignInSurfaceTimeout = SurfaceBound };
        harness.Shortcuts.HangEnablePinned = new TaskCompletionSource();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());

        await harness.Clock.WhenOneShotAsync(SurfaceBound);
        Assert.Equal(1, harness.Shortcuts.EnablePinnedCalls);
        Assert.Equal(1, harness.Scheduler.ScheduleCalls);

        harness.Clock.Advance(SurfaceBound);
        await coordinator.Completion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SignIn_TellsTheBabyMonitorWhoSignedIn()
    {
        var harness = new Harness();
        var user = Guid.NewGuid();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(user);
        await coordinator.Completion;

        Assert.Equal([(Guid?)user], harness.BabyMonitor.OwnerCalls);
    }

    [Fact]
    public async Task SignOut_DoesNotTouchTheBabyMonitor()
    {
        var harness = new Harness();
        var coordinator = harness.Create();

        harness.Session.RaiseSignedOut();
        await coordinator.Completion;

        Assert.Empty(harness.BabyMonitor.OwnerCalls);
        Assert.Empty(harness.BabyMonitor.StopAllCalls);
    }

    [Fact]
    public async Task BabyMonitorThatNeverAnswers_IsAbandonedAndNothingElseIsHeldUp()
    {
        var harness = new Harness { SignInSurfaceTimeout = SurfaceBound };
        harness.BabyMonitor.EnsureOwnerBehaviour = () => new TaskCompletionSource().Task;
        var coordinator = harness.Create();

        harness.Session.RaiseSignedIn(Guid.NewGuid());
        await harness.Clock.WhenOneShotAsync(SurfaceBound);
        harness.Clock.Advance(SurfaceBound);
        await coordinator.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains(harness.Log, line => line.Contains("baby monitor owner", StringComparison.OrdinalIgnoreCase)
            && line.Contains("did not complete", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly TimeSpan SurfaceBound = TimeSpan.FromSeconds(5);

    private static SceneSummaryResponse RunnableScene(Guid id, string name) => new(
        id, name, null, null, null, true, 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private sealed class Harness
    {
        public RecordingSessionService Session { get; } = new();

        public RecordingShortcutPublisher Shortcuts { get; } = new();

        public bool OmitShortcuts { get; set; }

        public FakeSettingsService Settings { get; } = new();

        public FakeReeveApiClient Api { get; } = new();

        public QuickSettingsSceneSlots Slots { get; }

        public RecordingTileRefresher Tiles { get; } = new();

        public RecordingWidgetUpdater FavouritesWidget { get; } = new();

        public RecordingWidgetUpdater PresenceWidget { get; } = new();

        public RecordingWidgetRefreshScheduler Scheduler { get; } = new();

        public DeviceSheetTarget SheetTarget { get; } = new();

        public RecordingFavourites Favourites { get; } = new();

        public RecordingSignedOutControlsPublisher ControlsPublisher { get; } = new();

        public FakeOfflineCacheStore OfflineCache { get; } = new();

        public FakeCameraStills CameraStills { get; } = new();

        public TwoFactorEnrollmentState EnrollmentCarrier { get; } = new();

        public PasskeyRecoveryCodeState PasskeyCodeCarrier { get; } = new();

        public RecordingSystemClipboard Clipboard { get; } = new();

        public bool OmitOfflineCache { get; set; }

        public bool OmitClipboard { get; set; }

        public TimeSpan? SignInSurfaceTimeout { get; set; }

        public RecordingBabyMonitorSessions BabyMonitor { get; } = new();

        public WatchedClock Clock { get; } = new(DateTimeOffset.UnixEpoch);

        public List<string> Log { get; } = new();

        public BackgroundLocationReporter LocationReporter { get; }

        public InMemoryNotificationCursorStore NotificationCursors { get; } = new();

        public Harness()
        {
            Slots = new QuickSettingsSceneSlots(Settings, Session, Api);
            LocationReporter = new BackgroundLocationReporter(
                Api, new FakeSessionManager(), new FakeInstallationIdProvider("install-test"), new FakeDeviceNameProvider());

            Tiles.MappedSlotCountProbe = () => QuickSettingsSceneSlots.SlotNumbers.Count(
                slot => Settings.GetSceneSlotAsync(slot).GetAwaiter().GetResult() is not null);
        }

        public SessionSurfaceCoordinator Create() => new(
            Session,
            BabyMonitor,
            CameraStills,
            shortcutPublisher: OmitShortcuts ? null : Shortcuts,
            quickSettingsSceneSlots: Slots,
            quickSettingsTileRefresher: Tiles,
            widgetUpdaters: new IWidgetUpdater[] { FavouritesWidget, PresenceWidget },
            widgetRefreshScheduler: Scheduler,
            deviceSheetTarget: SheetTarget,
            favouritesService: Favourites,
            signedOutControlsPublisher: ControlsPublisher,
            offlineCacheStore: OmitOfflineCache ? null : OfflineCache,
            twoFactorEnrollmentState: EnrollmentCarrier,
            passkeyRecoveryCodeState: PasskeyCodeCarrier,
            systemClipboard: OmitClipboard ? null : Clipboard,
            log: Log.Add,
            signInSurfaceTimeout: SignInSurfaceTimeout,
            timeProvider: Clock,
            locationReporter: LocationReporter,
            notificationCursorStore: NotificationCursors);

        public async Task QueueUnsentLocationFixAsync()
        {
            var previous = Api.UpdateMyLocationHandler;
            Api.UpdateMyLocationHandler = (_, _) => throw new InvalidOperationException("offline");
            try
            {
                await LocationReporter.ReportAsync(new LocationInfo(52.2, 21.0), sessionEpoch: 0, CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                Api.UpdateMyLocationHandler = previous;
            }
        }
    }


    private sealed class RecordingSessionService : ISessionService
    {
        public event EventHandler? SessionChanged;

        public string BaseUrl => "https://home.example.com";

        public CurrentUserResponse? CurrentUser { get; private set; }

        public bool IsAuthenticated { get; private set; }

        public void RaiseSignedOut()
        {
            CurrentUser = null;
            IsAuthenticated = false;
            SessionChanged?.Invoke(this, SessionChangedEventArgs.AuthoritativeTeardown);
        }

        public void RaiseBaseUrlChangedWhileUnauthenticated() =>
            SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);

        public void RaiseBareEventWhileUnauthenticated() => SessionChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseSignedIn()
        {
            IsAuthenticated = true;
            SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);
        }

        public void RaiseSignedIn(Guid userId)
        {
            CurrentUser = new CurrentUserResponse(
                userId, $"user-{userId:N}", "Test User", null, false, [], ["scenes.control"]);
            IsAuthenticated = true;
            SessionChanged?.Invoke(this, SessionChangedEventArgs.NotATeardown);
        }

        public void RehydrateAuthenticatedWithoutEvent() => IsAuthenticated = true;

        public void FailProbeKeepingTheCookieWithoutEvent()
        {
            CurrentUser = null;
            IsAuthenticated = false;
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<LoginClientResponse> LoginAsync(string userName, string password, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> VerifyTwoFactorAsync(string challengeToken, string? totp, string? backupCode, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> SignInWithOidcAsync(Guid providerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<WebAuthnBeginAssertionResponse> BeginPasskeyAsync(string challengeToken, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> CompletePasskeyAsync(string challengeToken, string assertionResponseJson, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task LogoutAsync(CancellationToken cancellationToken = default)
        {
            RaiseSignedOut();
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingShortcutPublisher : IShortcutPublisher
    {
        public int RemoveAllCalls { get; private set; }

        public int DisablePinnedCalls { get; private set; }

        public int EnablePinnedCalls { get; private set; }

        public string? DisablePinnedMessage { get; private set; }

        public bool FailEnablePinned { get; set; }

        public TaskCompletionSource? HangEnablePinned { get; set; }

        public bool FailRemoveAll { get; set; }

        public TaskCompletionSource? HangRemoveAll { get; set; }

        public TaskCompletionSource RemoveAllEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RemoveAllAsync()
        {
            RemoveAllCalls++;
            RemoveAllEntered.TrySetResult();
            if (HangRemoveAll is { } hang)
            {
                return hang.Task;
            }

            return FailRemoveAll
                ? Task.FromException(new InvalidOperationException("dead binder"))
                : Task.CompletedTask;
        }

        public Task DisablePinnedAsync(string message)
        {
            DisablePinnedCalls++;
            DisablePinnedMessage = message;
            return Task.CompletedTask;
        }

        public Task EnablePinnedAsync()
        {
            EnablePinnedCalls++;
            if (HangEnablePinned is { } hang)
            {
                return hang.Task;
            }

            return FailEnablePinned
                ? Task.FromException(new InvalidOperationException("dead binder"))
                : Task.CompletedTask;
        }
    }

    private sealed class RecordingTileRefresher : IQuickSettingsTileRefresher
    {
        public int RelabelCalls { get; private set; }

        public bool Fail { get; set; }

        public Func<int>? MappedSlotCountProbe { get; set; }

        public int? MappedSlotsAtRelabel { get; private set; }

        public Task RequestRelabelAsync()
        {
            RelabelCalls++;
            MappedSlotsAtRelabel = MappedSlotCountProbe?.Invoke();
            return Fail ? Task.FromException(new InvalidOperationException("dead binder")) : Task.CompletedTask;
        }
    }

    private sealed class RecordingWidgetUpdater : IWidgetUpdater
    {
        public int RefreshCalls { get; private set; }

        public bool Fail { get; set; }

        public TaskCompletionSource? Hang { get; set; }

        public Func<int>? MappedSlotCountProbe { get; set; }

        public int? MappedSlotsAtRefresh { get; private set; }

        public Task RefreshAsync()
        {
            RefreshCalls++;
            MappedSlotsAtRefresh = MappedSlotCountProbe?.Invoke();
            if (Hang is { } hang)
            {
                return hang.Task;
            }

            return Fail
                ? Task.FromException(new InvalidOperationException("dead widget host"))
                : Task.CompletedTask;
        }
    }

    private sealed class RecordingWidgetRefreshScheduler : IWidgetRefreshScheduler
    {
        public int ScheduleCalls { get; private set; }

        public int CancelCalls { get; private set; }

        public Task ScheduleAsync()
        {
            ScheduleCalls++;
            return Task.CompletedTask;
        }

        public Task CancelAsync()
        {
            CancelCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSignedOutControlsPublisher : ISignedOutControlsPublisher
    {
        public int PublishSignedOutCalls { get; private set; }

        public int PublishSignedInCalls { get; private set; }

        public Task PublishSignedOutAsync()
        {
            PublishSignedOutCalls++;
            return Task.CompletedTask;
        }

        public Task PublishSignedInAsync()
        {
            PublishSignedInCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSystemClipboard : ISystemClipboard
    {
        private string? label;

        public string? CurrentClipText { get; private set; }

        public int ClearCalls { get; private set; }

        public bool ThrowOnClear { get; set; }

        public bool ThrowOnRead { get; set; }

        public string? CurrentClipLabel => ThrowOnRead
            ? throw new InvalidOperationException("dead clipboard service")
            : label;

        public void Copy(string clipLabel, string text)
        {
            label = clipLabel;
            CurrentClipText = text;
        }

        public void ClearPrimaryClip()
        {
            ClearCalls++;
            if (ThrowOnClear)
            {
                throw new InvalidOperationException("dead clipboard service");
            }

            label = null;
            CurrentClipText = null;
        }
    }

    private sealed class RecordingFavourites : IFavouritesService
    {
        public int ClearCacheCalls { get; private set; }

        public Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());

        public Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<FavouriteWriteResult> SetAsync(IReadOnlyList<Guid> deviceIds, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public void ClearCache() => ClearCacheCalls++;
    }
}
