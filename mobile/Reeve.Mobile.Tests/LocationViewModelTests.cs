using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class LocationViewModelTests
{
    [Fact]
    public async Task RefreshAsync_should_surface_api_errors_without_throwing()
    {
        var apiClient = new FakeReeveApiClient
        {
            MyLatestLocationHandler = (_, _, _) => throw new ApiException(503, "location service offline")
        };
        var sut = new LocationViewModel(apiClient);

        await sut.RefreshAsync(CancellationToken.None);

        sut.MyLatestLocation.Should().BeNull();
        sut.StatusMessage.Should().Be("location service offline");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_should_map_a_404_to_a_neutral_empty_state_not_an_error()
    {
        var apiClient = new FakeReeveApiClient
        {
            MyLatestLocationHandler = (_, _, _) => throw new ApiException(404, "Not Found")
        };
        var sut = new LocationViewModel(apiClient)
        {
            StatusMessage = "stale"
        };

        await sut.RefreshAsync(CancellationToken.None);

        sut.MyLatestLocation.Should().BeNull();
        sut.StatusMessage.Should().BeEmpty("a never-reported location is a clean empty state, not an error");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_should_load_the_latest_location_and_clear_previous_errors()
    {
        var response = new UserLocationResponse(
            Guid.NewGuid(),
            52.2297,
            21.0122,
            null,
            8,
            null,
            null,
            DateTimeOffset.UtcNow,
            DeviceKind.Phone,
            "Pixel");
        var apiClient = new FakeReeveApiClient
        {
            MyLatestLocationHandler = (_, _, _) => Task.FromResult(response)
        };
        var sut = new LocationViewModel(apiClient)
        {
            StatusMessage = "stale"
        };

        await sut.RefreshAsync(CancellationToken.None);

        sut.MyLatestLocation.Should().Be(response);
        sut.StatusMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task LastUpdatedDisplay_renders_the_recorded_time_converted_to_local_time()
    {
        var recordedUtc = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.Zero);
        var response = new UserLocationResponse(
            Guid.NewGuid(), 52.2297, 21.0122, null, 8, null, null, recordedUtc, DeviceKind.Phone, "Pixel");
        var apiClient = new FakeReeveApiClient
        {
            MyLatestLocationHandler = (_, _, _) => Task.FromResult(response)
        };
        var sut = new LocationViewModel(apiClient);

        await sut.RefreshAsync(CancellationToken.None);

        sut.LastUpdatedDisplay.Should().Be($"Last updated: {recordedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
    }

    [Fact]
    public async Task LastUpdatedDisplay_is_empty_when_there_is_no_location()
    {
        var apiClient = new FakeReeveApiClient
        {
            MyLatestLocationHandler = (_, _, _) => throw new ApiException(404, "Not Found")
        };
        var sut = new LocationViewModel(apiClient);

        await sut.RefreshAsync(CancellationToken.None);

        sut.LastUpdatedDisplay.Should().BeEmpty();
    }
}
