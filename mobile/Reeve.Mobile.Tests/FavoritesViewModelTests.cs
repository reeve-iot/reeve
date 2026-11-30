using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class FavoritesViewModelTests
{
    [Fact]
    public async Task RefreshAsync_should_only_show_devices_from_user_favorites()
    {
        var favoriteDeviceId = Guid.NewGuid();
        var nonFavoriteDeviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [
                TestData.CreateTypedDeviceSummary(favoriteDeviceId, null, "Kitchen", null, "Lights"),
                TestData.CreateTypedDeviceSummary(nonFavoriteDeviceId, null, "Hall", null, "Sensors"),
            ]),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse([favoriteDeviceId], new Dictionary<string, object?>())),
        };

        var sut = new FavoritesViewModel(apiClient, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.FavoriteDevices.Should().ContainSingle();
        sut.FavoriteDevices.Single().Id.Should().Be(favoriteDeviceId);
        sut.StatusMessage.Should().Be("Showing 1 favorite devices.");
    }

    [Fact]
    public async Task RefreshAsync_should_show_empty_message_when_user_has_no_favorites()
    {
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            [
                TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, "Kitchen", null, "Lights"),
            ]),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse([], new Dictionary<string, object?>())),
        };

        var sut = new FavoritesViewModel(apiClient, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.FavoriteDevices.Should().BeEmpty();
        sut.StatusMessage.Should().Be("No favorite devices selected.");
    }

    [Theory]
    [InlineData("advanced")]
    [InlineData(null)]
    public async Task RefreshAsync_should_leave_out_a_favourite_coordinator_in_either_mode(string? viewMode)
    {
        var lamp = TestData.CreateTypedDeviceSummary(Guid.NewGuid(), null, "Kitchen", null, "Lights");
        var coordinator = lamp with { Id = Guid.NewGuid(), DeviceType = "Coordinator" };
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([lamp, coordinator]),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse(
                [lamp.Id, coordinator.Id],
                viewMode is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["viewMode"] = viewMode })),
        };

        var sut = new FavoritesViewModel(apiClient, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.RefreshAsync(CancellationToken.None);

        sut.FavoriteDevices.Should().ContainSingle().Which.Id.Should().Be(lamp.Id);
    }
}
