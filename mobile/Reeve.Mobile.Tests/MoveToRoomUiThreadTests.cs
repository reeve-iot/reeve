using System.ComponentModel;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class MoveToRoomUiThreadTests
{
    private static readonly Guid DeviceId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid Living = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Kitchen = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class UiContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) =>
            ThreadPool.QueueUserWorkItem(_ => Run(() => d(state)));

        public void Run(Action action)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                action();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public Task RunAsync(Func<Task> action)
        {
            Task? task = null;
            Run(() => task = action());
            return task!;
        }
    }

    private static void Answer<T>(TaskCompletionSource<T> source, T value) =>
        ThreadPool.QueueUserWorkItem(_ => source.SetResult(value));

    private static void Refuse<T>(TaskCompletionSource<T> source) =>
        ThreadPool.QueueUserWorkItem(_ => source.SetException(new HttpRequestException("offline")));

    private sealed class Picker
    {
        private readonly UiContext ui = new();
        private readonly List<(string Change, bool OnUi)> seen = [];

        public Picker()
        {
            Api = new FakeReeveApiClient
            {
                RoomsHandler = _ => Rooms.Task,
                UpdateDeviceAssignmentHandler = (_, _, _) => Assignment.Task,
                DeviceHandler = (_, _) => Task.FromResult(TestData.CreateDeviceDetail(DeviceId)),
            };
            Sut = new MoveToRoomViewModel(Api, TestLists.For(Api, new FakeDeviceUpdatesClient()));
            Sut.Initialize(DeviceId, Living);
            Sut.PropertyChanged += (_, e) => Record(e.PropertyName!);
            Sut.Rooms.CollectionChanged += (_, e) =>
            {
                Record($"Rooms.{e.Action}");
                foreach (var room in e.NewItems?.OfType<RoomOption>() ?? [])
                {
                    ((INotifyPropertyChanged)room).PropertyChanged += (_, p) => Record($"RoomOption.{p.PropertyName}");
                }
            };
            Sut.Moved = (_, _) => Record("Moved");
            Sut.Closed = () => Record("Closed");
        }

        public MoveToRoomViewModel Sut { get; }

        private FakeReeveApiClient Api { get; }

        public TaskCompletionSource<IReadOnlyCollection<RoomResponse>> Rooms { get; } = new();

        public TaskCompletionSource<DeviceAssignmentResponse> Assignment { get; } = new();

        public IReadOnlyList<string> Changes => [.. seen.Select(entry => entry.Change)];

        public IReadOnlyList<string> OffUi => [.. seen.Where(entry => !entry.OnUi).Select(entry => entry.Change)];

        public Task LoadAsync() => ui.RunAsync(() => Sut.LoadRoomsAsync());

        public Task MoveToKitchenAsync() =>
            ui.RunAsync(() => Sut.MoveToCommand.ExecuteAsync(Sut.Rooms.Single(room => room.Id == Kitchen)));

        public async Task LoadedAsync()
        {
            var load = LoadAsync();
            Answer(Rooms, [TestData.CreateRoom(Living, "Living room", 1), TestData.CreateRoom(Kitchen, "Kitchen", 2)]);
            await load;
            seen.Clear();
        }

        private void Record(string change)
        {
            lock (seen)
            {
                seen.Add((change, ReferenceEquals(SynchronizationContext.Current, ui)));
            }
        }
    }

    [Fact]
    public async Task The_room_list_is_filled_on_the_ui_thread()
    {
        var picker = new Picker();

        var load = picker.LoadAsync();
        Answer(picker.Rooms, [TestData.CreateRoom(Living, "Living room", 1)]);
        await load;

        picker.Changes.Should().Contain("Rooms.Add");
        picker.OffUi.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_room_read_is_shown_on_the_ui_thread()
    {
        var picker = new Picker();

        var load = picker.LoadAsync();
        Refuse(picker.Rooms);
        await load;

        picker.Changes.Should().Contain("ErrorMessage");
        picker.OffUi.Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_selects_and_closes_on_the_ui_thread()
    {
        var picker = new Picker();
        await picker.LoadedAsync();

        var move = picker.MoveToKitchenAsync();
        Answer(picker.Assignment, new DeviceAssignmentResponse(DeviceId, Kitchen, DateTimeOffset.UnixEpoch));
        await move;

        picker.Changes.Should().Contain(["SelectedRoomId", "RoomOption.IsSelected", "Moved", "Closed", "IsBusy"]);
        picker.OffUi.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_move_is_taken_back_on_the_ui_thread()
    {
        var picker = new Picker();
        await picker.LoadedAsync();

        var move = picker.MoveToKitchenAsync();
        Refuse(picker.Assignment);
        await move;

        picker.Changes.Should().Contain(["SelectedRoomId", "ErrorMessage", "IsBusy"]);
        picker.OffUi.Should().BeEmpty();
    }
}
