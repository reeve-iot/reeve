using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

internal static class SystemControlsFeedFixtures
{
    public static readonly Guid LightId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid OutletId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid SwitchId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public const string HouseName = "Willow Cottage";

    public static string GangControlId(Guid deviceId, int index) => $"{deviceId}:ch{index}";

    public static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    public static CanonicalCapabilityStateValue Number(double value) => new(CapabilityKind.Number, Number: value);

    public static CapabilityAvailability Cap(
        string key,
        CapabilityKind kind,
        bool critical = false,
        double? min = null,
        double? max = null,
        double? step = null,
        params ChannelLabel[] channelLabels) =>
        new(
            key,
            kind,
            Controllable: true,
            Label: key,
            AllowedTokens: null,
            Unit: null,
            Min: min,
            Max: max,
            Step: step,
            ChannelLabels: channelLabels.Length == 0 ? null : channelLabels,
            IsCritical: critical);

    public static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(
        params (string Key, CanonicalCapabilityStateValue? Value)[] entries)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            map[key] = value;
        }

        return map;
    }

    public static TypedDeviceSummaryResponse Device(
        Guid id,
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state,
        string friendlyName = "Hall lamp",
        string? roomName = "Hallway",
        DateTimeOffset? capturedAtUtc = null) =>
        new(
            Id: id,
            SourceId: "src-" + id,
            FriendlyName: friendlyName,
            DeviceType: deviceType,
            Availability: "online",
            RoomId: roomName is null ? null : Guid.Parse("33333333-3333-3333-3333-333333333333"),
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: capturedAtUtc,
            LastSeenAtUtc: capturedAtUtc,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: State(state));

    public static TypedDeviceSummaryResponse Light(
        bool isOn = true,
        bool powerIsCritical = false,
        DateTimeOffset? capturedAtUtc = null) =>
        Device(
            LightId,
            "light",
            DeviceType.Light,
            [
                Cap("light.isOn", CapabilityKind.Toggle, critical: powerIsCritical),
                Cap("light.brightness", CapabilityKind.Number, min: 0, max: 100, step: 1),
            ],
            [("light.isOn", Toggle(isOn)), ("light.brightness", Number(40))],
            capturedAtUtc: capturedAtUtc);

    public static TypedDeviceSummaryResponse TwoGangOutlet(
        bool channelsAreCritical = true,
        DateTimeOffset? capturedAtUtc = null) =>
        Device(
            OutletId,
            "outlet",
            DeviceType.Outlet,
            [
                Cap(
                    "outlet.channels",
                    CapabilityKind.Channel,
                    critical: channelsAreCritical,
                    channelLabels: [new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")]),
            ],
            [
                ("outlet.channels[1].isOn", Toggle(true)),
                ("outlet.channels[2].isOn", Toggle(false)),
            ],
            friendlyName: "Server socket",
            roomName: "Study",
            capturedAtUtc: capturedAtUtc);

    public static TypedDeviceSummaryResponse UnlabelledSwitch(bool channelsAreCritical, params int[] gangs) =>
        Device(
            SwitchId,
            "switch",
            DeviceType.Switch,
            [Cap("switch.channels", CapabilityKind.Channel, critical: channelsAreCritical)],
            gangs
                .Select(index => ($"switch.channels[{index}].isOn", (CanonicalCapabilityStateValue?)Toggle(false)))
                .ToArray(),
            friendlyName: "Workshop switch",
            roomName: "Workshop");

    public static TypedDeviceDetailResponse AsDetail(TypedDeviceSummaryResponse s) =>
        new(
            Id: s.Id,
            SourceId: s.SourceId,
            FriendlyName: s.FriendlyName,
            DeviceType: s.DeviceType,
            Availability: s.Availability,
            RoomId: s.RoomId,
            RoomName: s.RoomName,
            CategoryId: s.CategoryId,
            CategoryKey: s.CategoryKey,
            CategoryName: s.CategoryName,
            CapturedAtUtc: s.CapturedAtUtc,
            LastSeenAtUtc: s.LastSeenAtUtc,
            Freshness: s.Freshness,
            State: null,
            IsControllable: s.IsControllable,
            Capabilities: Array.Empty<DeviceCapabilityResponse>(),
            EffectiveAccess: s.EffectiveAccess,
            UnmappedProperties: s.UnmappedProperties,
            RecentCommands: Array.Empty<DeviceCommandLogResponse>(),
            AvailabilityDescriptor: s.AvailabilityDescriptor,
            CanonicalState: s.CanonicalState);

    public static DeviceStateChangedEvent StateEvent(
        TypedDeviceSummaryResponse device,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState = null,
        DateTimeOffset? capturedAtUtc = null) =>
        new(
            DeviceId: device.Id,
            State: null,
            CapturedAtUtc: capturedAtUtc ?? DateTimeOffset.UnixEpoch,
            LastSeenAtUtc: capturedAtUtc ?? DateTimeOffset.UnixEpoch,
            Freshness: "fresh",
            DeviceType: device.DeviceType,
            CanonicalState: canonicalState ?? device.CanonicalState);

    public static DeviceDefinitionChangedEvent DefinitionEvent(TypedDeviceSummaryResponse device) =>
        new(device.Id, device.DeviceType, device.AvailabilityDescriptor, []);
}

internal sealed class TestClock
{
    private long ticks;

    public TestClock(DateTimeOffset start) => ticks = start.UtcTicks;

    public DateTimeOffset UtcNow => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

    public Func<DateTimeOffset> Now => () => UtcNow;

    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
}

internal sealed class RecordingControlsSink
{
    private readonly object gate = new();
    private int active;
    private TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<IReadOnlyList<SystemControlDescriptor>> Batches { get; } = [];

    public List<Exception> Errors { get; } = [];

    public int ConcurrentEntries;

    public HashSet<int> ThreadIds { get; } = [];

    public TaskCompletionSource? Entered { get; set; }

    public Task? Hold { get; set; }

    public IReadOnlyList<SystemControlDescriptor> LastBatch
    {
        get
        {
            lock (gate)
            {
                return Batches[^1];
            }
        }
    }

    public int BatchCount
    {
        get
        {
            lock (gate)
            {
                return Batches.Count;
            }
        }
    }

    public async Task DeliveredUntilAsync(Func<bool> condition)
    {
        while (true)
        {
            var next = Volatile.Read(ref delivered).Task;
            if (condition())
            {
                return;
            }

            await next.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    public void OnNext(IReadOnlyList<SystemControlDescriptor> descriptors)
    {
        if (Interlocked.Increment(ref active) > 1)
        {
            Interlocked.Increment(ref ConcurrentEntries);
        }

        try
        {
            lock (gate)
            {
                Batches.Add(descriptors);
                ThreadIds.Add(Environment.CurrentManagedThreadId);
            }

            Interlocked
                .Exchange(ref delivered, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                .SetResult();
            Entered?.TrySetResult();
            Hold?.Wait();
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    public void OnError(Exception error)
    {
        lock (gate)
        {
            Errors.Add(error);
        }
    }
}
