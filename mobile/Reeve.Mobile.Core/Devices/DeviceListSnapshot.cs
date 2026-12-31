using System.Collections.Immutable;
using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public sealed record ListedDevice(TypedDeviceSummaryResponse Summary, DateTimeOffset DescriptorReadAtUtc);

public abstract record DeviceListSnapshot
{
    private DeviceListSnapshot(ImmutableArray<ListedDevice> devices) => Devices = devices;

    public ImmutableArray<ListedDevice> Devices { get; init; }

    public IReadOnlyList<TypedDeviceSummaryResponse> Summaries() => [.. Devices.Select(device => device.Summary)];

    public ListedDevice? Find(Guid deviceId) => Devices.FirstOrDefault(device => device.Summary.Id == deviceId);

    public sealed record Empty : DeviceListSnapshot
    {
        public Empty()
            : base([])
        {
        }
    }

    public sealed record Saved : DeviceListSnapshot
    {
        public Saved(ImmutableArray<ListedDevice> devices)
            : base(devices)
        {
        }
    }

    public sealed record Answered : DeviceListSnapshot
    {
        public Answered(ImmutableArray<ListedDevice> devices, long answerNumber, object? stream, DateTimeOffset fetchedAt)
            : base(devices)
        {
            AnswerNumber = answerNumber;
            Stream = stream;
            FetchedAt = fetchedAt;
        }

        public long AnswerNumber { get; }

        public object? Stream { get; }

        public DateTimeOffset FetchedAt { get; }
    }
}

public abstract record DeviceListChange
{
    private DeviceListChange()
    {
    }

    public sealed record Replaced : DeviceListChange;

    public sealed record DevicePatched(Guid DeviceId, bool FromServer) : DeviceListChange;

    public sealed record Forgotten : DeviceListChange;
}
