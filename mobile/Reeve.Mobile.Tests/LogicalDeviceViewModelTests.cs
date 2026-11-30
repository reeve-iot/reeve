using AwesomeAssertions;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public class LogicalDevicesViewModelTests
{
    private readonly FakeReeveApiClient _apiClient = new();
    private readonly FakeNavigator _navigator = new();
    private readonly LogicalDevicesViewModel _viewModel;

    public LogicalDevicesViewModelTests()
    {
        _viewModel = new LogicalDevicesViewModel(_apiClient, _navigator);
    }

    [Fact]
    public async Task RefreshAsync_ShouldLoadLogicalDevices()
    {
        var pagedResult = TestData.CreateLogicalDevicesPagedResult();
        _apiClient.LogicalDevicesHandler = (_, _, _) => Task.FromResult(pagedResult);

        await _viewModel.RefreshCommand.ExecuteAsync(null);

        _viewModel.LogicalDevices.Should().HaveCount(pagedResult.Items.Count);
        _viewModel.StatusMessage.Should().Contain("2 logical devices");
        _viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_ShouldOrderDevicesByName()
    {
        var device1 = TestData.CreateLogicalDevice(Guid.NewGuid(), "Zebra Light");
        var device2 = TestData.CreateLogicalDevice(Guid.NewGuid(), "Alpha Sensor", "Sensor");
        var pagedResult = new PagedResult<LogicalDeviceDto>([device1, device2], 2, 0, 20);
        _apiClient.LogicalDevicesHandler = (_, _, _) => Task.FromResult(pagedResult);

        await _viewModel.RefreshCommand.ExecuteAsync(null);

        _viewModel.LogicalDevices[0].FriendlyName.Should().Be("Alpha Sensor");
        _viewModel.LogicalDevices[1].FriendlyName.Should().Be("Zebra Light");
    }

    [Fact]
    public async Task RefreshAsync_ShouldSetStatusMessage_OnError()
    {
        _apiClient.LogicalDevicesHandler = (_, _, _) => throw new Exception("Network error");

        await _viewModel.RefreshCommand.ExecuteAsync(null);

        _viewModel.StatusMessage.Should().Be("Network error");
        _viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshAsync_ShouldPageThroughAllResults_WhenMoreThanOnePage()
    {
        var devices = Enumerable.Range(0, 250)
            .Select(i => TestData.CreateLogicalDevice(Guid.NewGuid(), $"Device {i:D3}"))
            .ToList();
        var pageRequests = new List<int>();
        _apiClient.LogicalDevicesHandler = (pageIndex, pageSize, _) =>
        {
            pageRequests.Add(pageIndex);
            var page = devices.Skip(pageIndex * pageSize).Take(pageSize).ToList();
            return Task.FromResult(new PagedResult<LogicalDeviceDto>(page, devices.Count, pageIndex, pageSize));
        };

        await _viewModel.RefreshCommand.ExecuteAsync(null);

        _viewModel.LogicalDevices.Should().HaveCount(250, "every logical device must be loaded, not just the first page");
        _viewModel.StatusMessage.Should().Contain("250 logical devices");
        pageRequests.Should().HaveCountGreaterThan(1, "more than one page must be fetched to cover 250 devices");
    }

    [Fact]
    public async Task RefreshAsync_ShouldStop_WhenAPageIsEmpty_EvenIfTotalCountIsLarger()
    {
        var calls = 0;
        _apiClient.LogicalDevicesHandler = (pageIndex, pageSize, _) =>
        {
            calls++;
            var items = pageIndex == 0
                ? (IReadOnlyList<LogicalDeviceDto>)[TestData.CreateLogicalDevice(Guid.NewGuid(), "Only One")]
                : [];
            return Task.FromResult(new PagedResult<LogicalDeviceDto>(items, TotalCount: 9999, pageIndex, pageSize));
        };

        await _viewModel.RefreshCommand.ExecuteAsync(null);

        _viewModel.LogicalDevices.Should().HaveCount(1);
        calls.Should().Be(2, "the loop must stop as soon as a page returns no items");
        _viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task OpenLogicalDeviceAsync_ShouldNavigateToDevice()
    {
        var deviceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var device = TestData.CreateLogicalDevice(deviceId);

        await _viewModel.OpenLogicalDeviceCommand.ExecuteAsync(device);

        _navigator.LastRoute.Should().Be("logical-device");
        _navigator.LastLogicalDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task OpenLogicalDeviceAsync_ShouldNotNavigate_WhenDeviceIsNull()
    {
        await _viewModel.OpenLogicalDeviceCommand.ExecuteAsync(null);

        _navigator.LastRoute.Should().BeNull();
    }
}

public class LogicalDeviceDetailViewModelTests
{
    private readonly FakeReeveApiClient _apiClient = new();
    private readonly FakeNavigator _navigator = new();
    private readonly LogicalDeviceDetailViewModel _viewModel;

    public LogicalDeviceDetailViewModelTests()
    {
        _viewModel = new LogicalDeviceDetailViewModel(_apiClient, _navigator);
    }

    [Fact]
    public async Task LoadAsync_ShouldLoadDeviceAndSources()
    {
        var deviceId = Guid.NewGuid();
        var device = TestData.CreateLogicalDevice(deviceId);
        _apiClient.LogicalDeviceHandler = (id, _) =>
        {
            id.Should().Be(deviceId);
            return Task.FromResult(device);
        };

        await _viewModel.LoadAsync(deviceId);

        _viewModel.Device.Should().NotBeNull();
        _viewModel.Device!.Id.Should().Be(deviceId);
        _viewModel.Sources.Should().HaveCount(device.Sources.Count);
        _viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task LoadAsync_ShouldOrderSourcesByPriority()
    {
        var deviceId = Guid.NewGuid();
        var source1 = new DeviceSourceDto(Guid.NewGuid(), Guid.NewGuid(), null, null, "ext-1", "Light", null, SourceHealth.Online, DateTimeOffset.UtcNow, 1, []);
        var source2 = new DeviceSourceDto(Guid.NewGuid(), Guid.NewGuid(), null, null, "ext-2", "Light", null, SourceHealth.Online, DateTimeOffset.UtcNow, 0, [new DeviceCapabilityDto("state", "State", true)]);
        var device = new LogicalDeviceDto(deviceId, "Light", "Test Light", null, FailoverPolicy.PreferPrimary, source2.Id, [source1, source2], DateTimeOffset.UtcNow);
        _apiClient.LogicalDeviceHandler = (_, _) => Task.FromResult(device);

        await _viewModel.LoadAsync(deviceId);

        _viewModel.Sources[0].Priority.Should().Be(0);
        _viewModel.Sources[1].Priority.Should().Be(1);
    }

    [Fact]
    public async Task LoadAsync_ShouldSetStatusMessage_OnError()
    {
        var deviceId = Guid.NewGuid();
        _apiClient.LogicalDeviceHandler = (_, _) => throw new Exception("Not found");

        await _viewModel.LoadAsync(deviceId);

        _viewModel.StatusMessage.Should().Be("Not found");
        _viewModel.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task LoadAsync_ShouldNotReload_WhenAlreadyBusy()
    {
        var deviceId = Guid.NewGuid();
        var callCount = 0;
        _apiClient.LogicalDeviceHandler = (_, _) =>
        {
            callCount++;
            return Task.FromResult(TestData.CreateLogicalDevice(deviceId));
        };

        _viewModel.IsBusy = true;

        await _viewModel.LoadAsync(deviceId);

        callCount.Should().Be(0);
        _viewModel.IsBusy.Should().BeTrue();
    }
}
