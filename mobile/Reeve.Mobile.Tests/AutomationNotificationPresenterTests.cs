using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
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
        var presenter = new AutomationNotificationPresenter(
            client, permission, notifier, new FakeNotificationServer(), new InMemoryNotificationCursorStore(),
            new FakeSessionService(), new FakeTimeProvider());
        return (presenter, client, permission, notifier);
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

    private static readonly DateTimeOffset Now = new(2026, 7, 21, 14, 0, 0, TimeSpan.Zero);

    private sealed class FakeNotificationServer : INotificationApiClient
    {
        private readonly List<UserNotificationResponse> stored = [];

        public Exception? Fault { get; set; }

        public Task? Blocker { get; set; }

        public void Store(long id, string message, DateTimeOffset? createdAt = null, string level = "info") =>
            stored.Add(new UserNotificationResponse(id, "Gate", message, level, createdAt ?? Now));

        public void Reset() => stored.Clear();

        public async Task<UserNotificationListResponse> GetAfterAsync(long? after, CancellationToken cancellationToken = default)
        {
            if (Fault is not null)
            {
                throw Fault;
            }

            var latest = stored.Count == 0 ? 0 : stored.Max(item => item.Id);
            var response = new UserNotificationListResponse(
                after is null ? [] : [.. stored.Where(item => item.Id > after).OrderBy(item => item.Id).Take(50)], latest);
            if (Blocker is not null)
            {
                await Blocker;
            }

            return response;
        }
    }

    private sealed class Phone
    {
        public FakeDeviceUpdatesClient Hub { get; private set; } = new();

        public FakeLocalNotifier Notifier { get; } = new();

        public FakeNotificationServer Server { get; } = new();

        public InMemoryNotificationCursorStore Cursors { get; } = new();

        public FakeSessionService Session { get; } = new();

        public FakeTimeProvider Clock { get; } = new(Now);

        public IEnumerable<string> Messages => Notifier.Shown.Select(shown => shown.Message);

        public Task StartProcessAsync()
        {
            Hub = new FakeDeviceUpdatesClient();
            return new AutomationNotificationPresenter(
                Hub, new FakeNotificationPermissionService { Granted = true }, Notifier, Server, Cursors, Session, Clock)
                .StartAsync();
        }

        public void ReceiveLive(long id, string message) =>
            Hub.RaiseNotification(new AutomationNotificationEvent("Gate", message, "info", Now) { Id = id });
    }

    private static async Task<Phone> RunningPhoneAsync()
    {
        var phone = new Phone();
        await phone.StartProcessAsync();
        return phone;
    }

    [Fact]
    public async Task TheFirstRun_ShowsNoneOfTheMessagesFromBeforeIt()
    {
        var phone = new Phone();
        phone.Server.Store(1, "old");
        phone.Server.Store(2, "older");

        await phone.StartProcessAsync();
        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task AMessageMissedWhileDisconnected_IsShownOnceAfterTheReconnect()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "missed", level: "error");

        phone.Hub.RaiseResynchronised();
        phone.Hub.RaiseResynchronised();

        phone.Notifier.Shown.Should().Equal(("Gate", "missed", LocalNotificationImportance.High));
    }

    [Fact]
    public async Task AMessageMissedWhileTheAppWasNotRunning_IsShownOnceAtTheNextStart()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "missed");

        await phone.StartProcessAsync();
        await phone.StartProcessAsync();

        phone.Messages.Should().Equal("missed");
    }

    [Fact]
    public async Task ASessionThatResolvesAfterTheStart_CatchesUpThen()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "missed");
        phone.Session.IsAuthenticated = false;

        await phone.StartProcessAsync();
        phone.Messages.Should().BeEmpty();

        phone.Session.IsAuthenticated = true;
        phone.Session.RaiseSessionChanged();

        phone.Messages.Should().Equal("missed");
    }

    [Fact]
    public async Task AMessageSeenLive_IsNotShownAgainAfterAReconnectOrARestart()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "live");
        phone.ReceiveLive(1, "live");
        phone.Server.Store(2, "missed");

        phone.Hub.RaiseResynchronised();
        await phone.StartProcessAsync();

        phone.Messages.Should().Equal("live", "missed");
    }

    [Fact]
    public async Task AMessageOlderThanOneSeenLive_IsStillFetched()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "missed");
        phone.Server.Store(2, "live");
        phone.ReceiveLive(2, "live");

        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().Equal("live", "missed");
    }

    [Fact]
    public async Task AFrameThatArrivesAfterTheFetchShowedItsMessage_IsNotShownAgain()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "both ways");

        phone.Hub.RaiseResynchronised();
        phone.ReceiveLive(1, "both ways");

        phone.Messages.Should().Equal("both ways");
    }

    [Fact]
    public async Task AFrameThatArrivesDuringTheFetch_IsShownAtOnceAndOnlyOnce()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "both ways");
        var answer = new TaskCompletionSource();
        phone.Server.Blocker = answer.Task;

        var start = phone.StartProcessAsync();
        phone.ReceiveLive(1, "both ways");
        phone.Messages.Should().Equal("both ways");
        answer.SetResult();
        await start;

        phone.Messages.Should().Equal("both ways");
    }

    [Fact]
    public async Task AFailedFetch_LosesNothing()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "missed");
        phone.Server.Fault = new HttpRequestException("unreachable");
        phone.Hub.RaiseResynchronised();
        phone.Messages.Should().BeEmpty();

        phone.Server.Fault = null;
        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().Equal("missed");
    }

    [Fact]
    public async Task AServerWithoutTheMessageList_StillDeliversLiveFrames()
    {
        var phone = new Phone();
        phone.Server.Fault = new ApiException(404, "Not found");

        await phone.StartProcessAsync();
        phone.Hub.RaiseNotification(Frame(message: "live"));
        phone.Hub.RaiseNotification(Frame(message: "live"));

        phone.Messages.Should().Equal("live", "live");
    }

    [Fact]
    public async Task MoreMissedMessagesThanOnePage_AreAllShownInOrder()
    {
        var phone = await RunningPhoneAsync();
        for (var id = 1; id <= 120; id++)
        {
            phone.Server.Store(id, $"message {id}");
        }

        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().Equal(Enumerable.Range(1, 120).Select(id => $"message {id}"));
    }

    [Fact]
    public async Task ALongConnectionWithManyLiveMessages_RepeatsNoneAfterTheReconnect()
    {
        var phone = await RunningPhoneAsync();
        for (var id = 1; id <= AutomationNotificationPresenter.RememberedIds + 60; id++)
        {
            phone.Server.Store(id, $"message {id}");
            phone.ReceiveLive(id, $"message {id}");
        }

        phone.Hub.RaiseResynchronised();
        phone.ReceiveLive(1000, "newest");

        phone.Messages.Should().OnlyHaveUniqueItems().And.HaveCount(AutomationNotificationPresenter.RememberedIds + 61);
        phone.Cursors.Load()!.ShownIds.Should().HaveCount(AutomationNotificationPresenter.RememberedIds);
    }

    [Fact]
    public async Task AServerThatCountsFromAnEarlierIdAgain_IsFollowed()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(9, "before");
        phone.ReceiveLive(9, "before");
        phone.Hub.RaiseResynchronised();
        phone.Server.Reset();
        phone.Hub.RaiseResynchronised();
        phone.Server.Store(9, "after");

        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().Equal("before", "after");
    }

    [Fact]
    public async Task AnotherUserOnTheSamePhone_StartsWithTheirOwnFirstRun()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "from before");
        phone.Session.CurrentUser = TestData.DefaultUser with { Id = Guid.Parse("22222222-2222-2222-2222-222222222222") };

        phone.Session.RaiseSessionChanged();
        phone.Messages.Should().BeEmpty();

        phone.Server.Store(2, "missed");
        phone.Hub.RaiseResynchronised();
        phone.Messages.Should().Equal("missed");
    }

    [Fact]
    public async Task AnAnswerThatArrivesAfterSignOut_IsNotShown()
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "private");
        var answer = new TaskCompletionSource();
        phone.Server.Blocker = answer.Task;

        var start = phone.StartProcessAsync();
        phone.Session.IsAuthenticated = false;
        phone.Cursors.Clear();
        answer.SetResult();
        await start;

        phone.Messages.Should().BeEmpty();
        phone.Cursors.Load().Should().BeNull();
    }

    [Theory]
    [InlineData(4, "door open")]
    [InlineData(6, "Sent 13:54: door open")]
    [InlineData(15 * 60, "Sent 2026-07-20 23:00: door open")]
    public async Task ALateMessage_SaysWhenItWasSent(int minutesLate, string expected)
    {
        var phone = await RunningPhoneAsync();
        phone.Server.Store(1, "door open", Now.AddMinutes(-minutesLate));

        phone.Hub.RaiseResynchronised();

        phone.Messages.Should().Equal(expected);
    }

    private sealed class AnsweringHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Requested { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri!.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Theory]
    [InlineData(null, "/api/notifications")]
    [InlineData(7L, "/api/notifications?after=7&limit=50")]
    public async Task TheMessageList_IsReadAfterTheGivenId(long? after, string expected)
    {
        var handler = new AnsweringHandler(HttpStatusCode.OK, """
            {"items":[{"id":8,"title":"Gate","message":"open","level":"info","createdAtUtc":"2026-07-21T14:00:00Z","cameraMedia":null}],"latestId":8}
            """);
        var client = new NotificationApiClient(new HttpClient(handler), new FakeSessionManager());

        var page = await client.GetAfterAsync(after);

        handler.Requested.Should().Be(expected);
        page.LatestId.Should().Be(8);
        page.Items.Should().Equal(new UserNotificationResponse(8, "Gate", "open", "info", Now));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.NotFound, 0)]
    public async Task ARefusedMessageList_EndsTheSessionOnlyWhenItIsNoLongerValid(HttpStatusCode status, int notifications)
    {
        var session = new FakeSessionManager();
        var client = new NotificationApiClient(new HttpClient(new AnsweringHandler(status, "{}")), session);

        var read = () => client.GetAfterAsync(1);

        (await read.Should().ThrowAsync<ApiException>()).Which.StatusCode.Should().Be((int)status);
        session.UnauthorizedNotifications.Should().Be(notifications);
    }
}
