using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public class OnboardingViewModelTests
{
    private readonly FakeOnboardingApiClient _apiClient = new();
    private readonly FakeDialogService _dialogService = new();
    private readonly FakeNavigator _navigator = new();
    private readonly FakeSettingsService _settingsService = new();

    private static DeviceOnboardingOfferDto Offer(string kind, string displayName, Guid? pluginInstanceId = null)
        => new(kind, pluginInstanceId ?? Guid.NewGuid(), displayName, new DeviceOnboardingContextDto());

    private OnboardingViewModel CreateViewModel(params IOnboardingHandler[] handlers)
    {
        var registry = new OnboardingHandlerRegistry(handlers);
        return new OnboardingViewModel(
            _apiClient, registry, _dialogService, _navigator, _settingsService, (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task LoadOffersAsync_PopulatesOffersFromClient_AndTogglesBusy()
    {
        var offers = new List<DeviceOnboardingOfferDto>
        {
            Offer("matter", "Matter"),
            Offer("zwave", "Z-Wave"),
        };

        var busyDuringLoad = false;
        var clientCalled = false;
        _apiClient.OffersHandler = _ =>
        {
            clientCalled = true;
            busyDuringLoad = true;
            return Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(offers);
        };

        var vm = CreateViewModel();

        _apiClient.OffersHandler = _ =>
        {
            clientCalled = true;
            busyDuringLoad = vm.IsBusy;
            return Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(offers);
        };

        await vm.LoadOffersAsync();

        clientCalled.Should().BeTrue();
        busyDuringLoad.Should().BeTrue("IsBusy must be set while offers are being fetched");
        vm.IsBusy.Should().BeFalse("IsBusy must be cleared once the load completes");
        vm.Offers.Should().HaveCount(2);
        vm.Offers.Select(o => o.Label).Should().Contain(l => l.Contains("Matter"))
            .And.Contain(l => l.Contains("Z-Wave"));
        vm.Offers.Select(o => o.Kind).Should().BeEquivalentTo(["matter", "zwave"]);
    }

    [Fact]
    public async Task LoadOffersAsync_DisambiguatesTwoOffersOfSameKindWithCollidingDisplayNames()
    {
        var first = Offer("matter", "Matter", Guid.NewGuid());
        var second = Offer("matter", "Matter", Guid.NewGuid());
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([first, second]);

        var vm = CreateViewModel();
        await vm.LoadOffersAsync();

        vm.Offers.Should().HaveCount(2);
        var labels = vm.Offers.Select(o => o.Label).ToList();
        labels.Should().OnlyHaveUniqueItems("colliding display names must be disambiguated");

        vm.Offers.Select(o => o.Offer.PluginInstanceId)
            .Should().BeEquivalentTo([first.PluginInstanceId, second.PluginInstanceId]);
    }

    [Fact]
    public async Task LoadOffersAsync_SameKindDistinctNames_KeepsPlainAddLabels()
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            Offer("matter", "Living Room Hub"),
            Offer("matter", "Bedroom Hub"),
        ]);

        var vm = CreateViewModel();
        await vm.LoadOffersAsync();

        vm.Offers.Select(o => o.Label).Should().BeEquivalentTo(["Add Living Room Hub", "Add Bedroom Hub"]);
    }

    [Fact]
    public async Task StartAsync_WithRegisteredHandler_PassesExactOfferToHandler()
    {
        var handler = new FakeOnboardingHandler("matter");
        var offer = Offer("matter", "Matter");
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([offer]);

        var vm = CreateViewModel(handler);
        await vm.LoadOffersAsync();

        await vm.StartAsync(vm.Offers.Single());

        handler.StartedOffers.Should().ContainSingle().Which.Should().BeSameAs(offer);
        _dialogService.Alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task StartAsync_WithUnknownKind_ShowsUpdateMessage_AndDoesNotCrash()
    {
        var otherHandler = new FakeOnboardingHandler("matter");
        var offer = Offer("some-future-kind", "Future Device");
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([offer]);

        var vm = CreateViewModel(otherHandler);
        await vm.LoadOffersAsync();

        await vm.StartAsync(vm.Offers.Single());

        otherHandler.StartedOffers.Should().BeEmpty("an unrelated handler must not be invoked");
        _dialogService.Alerts.Should().ContainSingle();
        var alert = _dialogService.Alerts.Single();
        alert.Title.Should().Be("Update required");
        alert.Message.Should().Be("Update the app to add this device type.");
    }

    [Fact]
    public async Task LoadOffersAsync_WhenClientThrows_ProducesATypedBody_NotAnAlert_AndClearsBusy()
    {
        _apiClient.OffersHandler = _ => throw new InvalidOperationException("boom");

        var vm = CreateViewModel();

        var act = async () => await vm.LoadOffersAsync();

        await act.Should().NotThrowAsync();
        _dialogService.Alerts.Should().BeEmpty("a failure is a step-shaped body, never a modal");
        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.CouldNotLoadOffers);
        vm.Outcome.Cause.Should().NotContain("boom", "the exception's own text is a developer artefact");
        vm.IsBusy.Should().BeFalse();
        vm.Offers.Should().BeEmpty();
    }
}

public class OnboardingApiClientTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task GetOffersAsync_UsesSharedHttpClient_AndHitsOffersEndpoint()
    {
        var handler = new RecordingHandler { ResponseJson = "[]" };
        var httpClient = new HttpClient(handler);
        var session = new FakeSessionManager { BaseUrl = "https://home.example/" };
        var client = new OnboardingApiClient(httpClient, session);

        await client.GetOffersAsync();

        handler.LastRequest.Should().NotBeNull();
        handler.LastRequest!.Method.Should().Be(HttpMethod.Get);
        handler.LastRequest.RequestUri!.AbsoluteUri.Should().Be("https://home.example/api/onboarding/offers");
    }

    [Fact]
    public async Task InitiateAsync_Treats201CreatedAsSuccess()
    {
        var dto = new DeviceOnboardingSessionDto(
            "session-1", "matter", Guid.NewGuid(), DeviceOnboardingSessionState.Pending,
            null, DeviceOnboardingFailureReasonKind.None, null, null);
        var handler = new RecordingHandler
        {
            StatusCode = HttpStatusCode.Created,
            ResponseJson = JsonSerializer.Serialize(dto, WebOptions),
        };
        var httpClient = new HttpClient(handler);
        var client = new OnboardingApiClient(httpClient, new FakeSessionManager());

        var result = await client.InitiateAsync(new InitiateDeviceOnboardingRequest("matter", Guid.NewGuid()));

        result.SessionId.Should().Be("session-1");
        result.Status.Should().Be(DeviceOnboardingSessionState.Pending);
        handler.LastRequest!.Method.Should().Be(HttpMethod.Post);
        handler.LastRequest.RequestUri!.AbsoluteUri.Should().EndWith("/api/onboarding/initiate");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string ResponseJson { get; set; } = "[]";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json"),
            });
        }
    }
}
