using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public class DeviceManagementViewModelTests
{
    private readonly FakeReeveApiClient _apiClient = new();
    private readonly FakeDialogService _dialogService = new();
    private readonly FakeNavigator _navigator = new();
    private readonly FakeOnboardingHandler _onboardingHandler = new("matter");
    private readonly IOnboardingHandlerRegistry _registry;
    private readonly DeviceManagementViewModel _viewModel;

    public DeviceManagementViewModelTests()
    {
        _registry = new OnboardingHandlerRegistry([_onboardingHandler]);
        _viewModel = new DeviceManagementViewModel(_apiClient, _dialogService, _navigator, _registry);
    }

    [Fact]
    public async Task RefreshAsync_ResumesPendingOnboarding()
    {
        await _viewModel.RefreshAsync();

        _onboardingHandler.ResumePendingCallCount.Should().Be(1);
    }

    [Fact]
    public async Task RefreshAsync_WhenResumeHandlerThrows_DoesNotThrow()
    {
        _onboardingHandler.ResumePendingBehavior = _ => throw new InvalidOperationException("still offline");

        var act = async () => await _viewModel.RefreshAsync();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartOnboardingAsync_ShouldNavigateToOnboarding()
    {
        await _viewModel.StartOnboardingAsync();

        _navigator.LastRoute.Should().Be("onboarding");
        _navigator.OnboardingNavigations.Should().Be(1);
    }

    [Fact]
    public async Task RenameDeviceAsync_ShouldCallApiAndRefresh_WhenNewNameIsProvided()
    {
        var deviceId = Guid.NewGuid();
        var device = new TypedDeviceSummaryResponse(
            deviceId,
            "source-1",
            "Old Name",
            "Light",
            "online",
            Guid.NewGuid(),
            "Room 1",
            Guid.NewGuid(),
            "lighting",
            "Lighting",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "fresh",
            true,
            new EffectiveDeviceAccessResponse(deviceId, true, true, "Role", null),
            [],
            null);

        var newName = "New Name";
        _dialogService.DisplayPromptHandler = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(newName);

        UpdateDeviceMetadataRequest? capturedRequest = null;
        _apiClient.UpdateDeviceMetadataHandler = (id, request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(new DeviceMetadataResponse(id, request.FriendlyName, new Dictionary<string, string?>(), DateTimeOffset.UtcNow, Array.Empty<string>()));
        };

        var refreshCalled = false;
        _apiClient.DevicesHandler = _ =>
        {
            refreshCalled = true;
            return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([device with { FriendlyName = newName }]);
        };

        await _viewModel.RenameDeviceAsync(device);

        capturedRequest.Should().NotBeNull();
        capturedRequest!.FriendlyName.Should().Be(newName);
        refreshCalled.Should().BeTrue();
        _viewModel.Devices.Should().ContainSingle(d => d.FriendlyName == newName);
    }

    [Fact]
    public async Task RenameDeviceAsync_ShouldNotCallApi_WhenNameIsSame()
    {
        var deviceId = Guid.NewGuid();
        var device = new TypedDeviceSummaryResponse(
            deviceId,
            "source-1",
            "Old Name",
            "Light",
            "online",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            "fresh",
            true,
            new EffectiveDeviceAccessResponse(deviceId, true, true, "Role", null),
            [],
            null);

        _dialogService.DisplayPromptHandler = (_, _, _, _, _, _, _, initialValue) => Task.FromResult<string?>(initialValue);

        var apiCalled = false;
        _apiClient.UpdateDeviceMetadataHandler = (_, _, _) =>
        {
            apiCalled = true;
            throw new Exception("Should not be called");
        };

        await _viewModel.RenameDeviceAsync(device);

        apiCalled.Should().BeFalse();
    }
}
