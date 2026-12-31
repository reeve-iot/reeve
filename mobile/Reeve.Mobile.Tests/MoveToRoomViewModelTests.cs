using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class MoveToRoomViewModelTests
{
    private static readonly Guid DeviceId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid LivingRoomId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid KitchenId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static RoomResponse Room(Guid id, string name, int sortOrder) => new(id, name, sortOrder, null, 0, 0);

    private static (MoveToRoomViewModel Vm, FakeReeveApiClient Api) BuildSut(Guid? currentRoomId)
    {
        var api = new FakeReeveApiClient
        {
            RoomsHandler = _ => Task.FromResult<IReadOnlyCollection<RoomResponse>>(new[]
            {
                Room(LivingRoomId, "Living room", 0),
                Room(KitchenId, "Kitchen", 1),
            }),
        };

        var vm = new MoveToRoomViewModel(api, TestLists.For(api, new FakeDeviceUpdatesClient()));
        vm.Initialize(DeviceId, currentRoomId);
        return (vm, api);
    }

    [Fact]
    public async Task LoadRoomsAsync_lists_rooms_with_an_unassigned_option_and_marks_the_current_room_selected()
    {
        var (vm, _) = BuildSut(currentRoomId: KitchenId);

        await vm.LoadRoomsAsync();

        vm.Rooms.Select(r => r.Name).Should().Equal("No room", "Living room", "Kitchen");
        vm.Rooms.Select(r => r.Id).Should().Equal(null, LivingRoomId, KitchenId);

        vm.Rooms.Single(r => r.IsSelected).Id.Should().Be(KitchenId);
        vm.SelectedRoomId.Should().Be(KitchenId);
    }

    [Fact]
    public async Task LoadRoomsAsync_marks_the_unassigned_option_selected_when_the_device_has_no_room()
    {
        var (vm, _) = BuildSut(currentRoomId: null);

        await vm.LoadRoomsAsync();

        var selected = vm.Rooms.Single(r => r.IsSelected);
        selected.Id.Should().BeNull();
        selected.Name.Should().Be("No room");
    }

    [Fact]
    public async Task LoadRoomsAsync_offline_doesNotThrow_surfacesError_andLeavesRoomsEmpty()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        api.RoomsHandler = _ => throw new HttpRequestException("offline");

        var act = async () => await vm.LoadRoomsAsync();

        await act.Should().NotThrowAsync();
        vm.Rooms.Should().BeEmpty();
        vm.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task LoadRoomsAsync_403_doesNotThrow_andSurfacesError()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        api.RoomsHandler = _ => throw new ApiException(403, "rooms.view denied");

        var act = async () => await vm.LoadRoomsAsync();

        await act.Should().NotThrowAsync();
        vm.Rooms.Should().BeEmpty();
        vm.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task MoveToAsync_calls_the_write_with_the_target_room_adopts_the_response_and_raises_close()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        await vm.LoadRoomsAsync();

        Guid? capturedDeviceId = null;
        Guid? capturedRoomId = null;
        api.UpdateDeviceAssignmentHandler = (id, req, _) =>
        {
            capturedDeviceId = id;
            capturedRoomId = req.RoomId;
            return Task.FromResult(new DeviceAssignmentResponse(id, req.RoomId, DateTimeOffset.UnixEpoch));
        };

        var closed = false;
        vm.Closed = () => closed = true;

        var kitchen = vm.Rooms.Single(r => r.Id == KitchenId);
        await vm.MoveToCommand.ExecuteAsync(kitchen);

        capturedDeviceId.Should().Be(DeviceId);
        capturedRoomId.Should().Be(KitchenId);
        vm.SelectedRoomId.Should().Be(KitchenId);
        vm.Rooms.Single(r => r.IsSelected).Id.Should().Be(KitchenId);
        vm.ErrorMessage.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
        closed.Should().BeTrue();
    }

    [Fact]
    public async Task MoveToAsync_adopts_the_response_room_even_when_the_server_returns_a_different_room()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        await vm.LoadRoomsAsync();

        api.UpdateDeviceAssignmentHandler = (id, _, _) =>
            Task.FromResult(new DeviceAssignmentResponse(id, LivingRoomId, DateTimeOffset.UnixEpoch));

        var kitchen = vm.Rooms.Single(r => r.Id == KitchenId);
        await vm.MoveToCommand.ExecuteAsync(kitchen);

        vm.SelectedRoomId.Should().Be(LivingRoomId);
    }

    [Fact]
    public async Task MoveToAsync_reverts_fully_and_surfaces_an_error_when_the_write_throws_403()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        await vm.LoadRoomsAsync();

        api.UpdateDeviceAssignmentHandler = (_, _, _) => throw new ApiException(403, "rooms.view denied");

        var closed = false;
        vm.Closed = () => closed = true;

        var kitchen = vm.Rooms.Single(r => r.Id == KitchenId);
        await vm.MoveToCommand.ExecuteAsync(kitchen);

        vm.SelectedRoomId.Should().Be(LivingRoomId);
        vm.Rooms.Single(r => r.IsSelected).Id.Should().Be(LivingRoomId);
        vm.Rooms.Where(r => r.IsSelected).Should().HaveCount(1);
        vm.ErrorMessage.Should().NotBeNullOrEmpty();
        vm.IsBusy.Should().BeFalse();
        closed.Should().BeFalse();
    }

    [Fact]
    public async Task MoveToAsync_reverts_fully_when_offline()
    {
        var (vm, api) = BuildSut(currentRoomId: KitchenId);
        await vm.LoadRoomsAsync();

        api.UpdateDeviceAssignmentHandler = (_, _, _) => throw new HttpRequestException("offline");

        var kitchen = vm.Rooms.Single(r => r.Id == KitchenId);
        var living = vm.Rooms.Single(r => r.Id == LivingRoomId);

        await vm.MoveToCommand.ExecuteAsync(living);

        vm.SelectedRoomId.Should().Be(KitchenId);
        vm.Rooms.Single(r => r.IsSelected).Id.Should().Be(KitchenId);
        kitchen.IsSelected.Should().BeTrue();
        living.IsSelected.Should().BeFalse();
        vm.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task MoveToAsync_clears_a_prior_error_on_a_subsequent_success()
    {
        var (vm, api) = BuildSut(currentRoomId: LivingRoomId);
        await vm.LoadRoomsAsync();

        var throwOnce = true;
        api.UpdateDeviceAssignmentHandler = (id, req, _) =>
        {
            if (throwOnce)
            {
                throwOnce = false;
                throw new ApiException(404, "gone");
            }

            return Task.FromResult(new DeviceAssignmentResponse(id, req.RoomId, DateTimeOffset.UnixEpoch));
        };

        var kitchen = vm.Rooms.Single(r => r.Id == KitchenId);
        await vm.MoveToCommand.ExecuteAsync(kitchen);
        vm.ErrorMessage.Should().NotBeNullOrEmpty();

        await vm.MoveToCommand.ExecuteAsync(kitchen);
        vm.ErrorMessage.Should().BeNull();
        vm.SelectedRoomId.Should().Be(KitchenId);
    }
}
