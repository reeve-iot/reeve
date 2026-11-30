using AwesomeAssertions;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class AutomationNotificationPresenterTests
{
    private static AutomationNotificationEvent Frame(
        string title = "Gate", string message = "Someone is at the gate", string? level = null) =>
        new(title, message, level ?? "info", DateTimeOffset.UtcNow);

    private static (AutomationNotificationPresenter Presenter, FakeDeviceUpdatesClient Client,
        FakeNotificationPermissionService Permission, FakeLocalNotifier Notifier) Build(bool granted = true)
    {
        var client = new FakeDeviceUpdatesClient();
        var permission = new FakeNotificationPermissionService { Granted = granted };
        var notifier = new FakeLocalNotifier();
        return (new AutomationNotificationPresenter(client, permission, notifier), client, permission, notifier);
    }

    [Fact]
    public async Task AnIncomingFrame_BecomesAnOsNotification()
    {
        var (presenter, client, _, notifier) = Build();

        await presenter.StartAsync();
        client.RaiseNotification(Frame());

        notifier.Shown.Should().ContainSingle();
        notifier.Shown[0].Title.Should().Be("Gate");
        notifier.Shown[0].Message.Should().Be("Someone is at the gate");
    }

    [Fact]
    public void WithoutStart_NothingIsShown()
    {
        var (_, client, _, notifier) = Build();

        client.RaiseNotification(Frame());

        notifier.Shown.Should().BeEmpty();
    }

    [Fact]
    public async Task StartingTwice_DoesNotShowEveryNotificationTwice()
    {
        var (presenter, client, _, notifier) = Build();

        await presenter.StartAsync();
        await presenter.StartAsync();
        client.RaiseNotification(Frame());

        client.NotificationSubscriberCount.Should().Be(1);
        notifier.Shown.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenThePermissionIsAlreadyGranted_NoPromptIsSpent()
    {
        var (presenter, _, permission, _) = Build(granted: true);

        await presenter.StartAsync();

        permission.RequestCalls.Should().Be(0);
        permission.HasCalls.Should().Be(1);
    }

    [Fact]
    public async Task WhenThePermissionIsMissing_ItIsRequested()
    {
        var (presenter, _, permission, _) = Build(granted: false);

        await presenter.StartAsync();

        permission.RequestCalls.Should().Be(1);
    }

    [Fact]
    public async Task APermissionRequestThatDidNotStick_IsRetriedOnTheNextStart()
    {
        var (presenter, _, permission, _) = Build(granted: false);
        permission.RequestSucceeds = false;

        await presenter.StartAsync();
        await presenter.StartAsync();

        permission.RequestCalls.Should().Be(2, "a request that did not result in a grant must be tried again");
    }

    [Fact]
    public async Task OnceTheGrantIsHeld_NoFurtherRequestIsMade()
    {
        var (presenter, _, permission, _) = Build(granted: false);

        await presenter.StartAsync();
        await presenter.StartAsync();
        await presenter.StartAsync();

        permission.RequestCalls.Should().Be(1);
    }

    [Fact]
    public async Task RepeatedStarts_NeverSubscribeTwice_EvenWhileTheGrantIsStillMissing()
    {
        var (presenter, client, permission, notifier) = Build(granted: false);
        permission.RequestSucceeds = false;

        await presenter.StartAsync();
        await presenter.StartAsync();
        await presenter.StartAsync();
        client.RaiseNotification(Frame());

        client.NotificationSubscriberCount.Should().Be(1);
        notifier.Shown.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenThePermissionApiThrows_TheSubscriptionStillStands()
    {
        var (presenter, client, permission, notifier) = Build(granted: false);
        permission.Fault = () => new InvalidOperationException("no activity");

        await presenter.StartAsync();
        client.RaiseNotification(Frame());

        notifier.Shown.Should().ContainSingle();
    }

    [Fact]
    public async Task AFrameWithNoTextAtAll_IsDropped()
    {
        var (presenter, client, _, notifier) = Build();

        await presenter.StartAsync();
        client.RaiseNotification(Frame(title: "   ", message: ""));

        notifier.Shown.Should().BeEmpty();
    }

    [Fact]
    public async Task AFrameWithOnlyAMessage_IsStillShown()
    {
        var (presenter, client, _, notifier) = Build();

        await presenter.StartAsync();
        client.RaiseNotification(Frame(title: "", message: "Someone is at the gate"));

        notifier.Shown.Should().ContainSingle();
        notifier.Shown[0].Message.Should().Be("Someone is at the gate");
    }

    private static async Task<LocalNotificationImportance> ImportanceDeliveredFor(string? level)
    {
        var (presenter, client, _, notifier) = Build();
        await presenter.StartAsync();
        client.RaiseNotification(new AutomationNotificationEvent("Gate", "At the gate", level!, DateTimeOffset.UtcNow));
        return notifier.Shown.Single().Importance;
    }

    [Theory]
    [InlineData("error", LocalNotificationImportance.High)]
    [InlineData("warning", LocalNotificationImportance.High)]
    [InlineData("success", LocalNotificationImportance.Low)]
    [InlineData("info", LocalNotificationImportance.Default)]
    [InlineData("", LocalNotificationImportance.Default)]
    [InlineData(null, LocalNotificationImportance.Default)]
    [InlineData("banana", LocalNotificationImportance.Default)]
    public async Task TheLevel_DecidesHowLoudlyWePost(string? level, LocalNotificationImportance expected)
    {
        (await ImportanceDeliveredFor(level)).Should().Be(expected);
    }

    [Theory]
    [InlineData("Error")]
    [InlineData("ERROR")]
    [InlineData("  error  ")]
    public async Task TheLevelIsReadCaseAndWhitespaceInsensitively(string level)
    {
        (await ImportanceDeliveredFor(level)).Should().Be(LocalNotificationImportance.High);
    }
}
