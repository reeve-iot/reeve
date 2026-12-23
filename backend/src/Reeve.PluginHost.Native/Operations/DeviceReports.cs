using Reeve.PluginAbstractions;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class DeviceReportOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.DeviceDiscovered, (host, request, token) => Sink(host).DeviceDiscoveredAsync(request.Device, token));
        operations.Handle(NativeOperations.DeviceRemoved, (host, request, token) => Sink(host).DeviceRemovedAsync(request.SourceId, token));
        operations.Handle(NativeOperations.DeviceState, (host, request, token) => ReportStateAsync(Sink(host), request, token));
        operations.Handle(NativeOperations.DeviceCapabilities, (host, request, token) => Sink(host).DeviceCapabilitiesChangedAsync(request.SourceId, request.Descriptor, token));
        operations.Handle(NativeOperations.DeviceAvailability, (host, request, token) => Sink(host).DeviceAvailabilityChangedAsync(request.SourceId, request.Online, token));
        operations.Handle(NativeOperations.DeviceEvent, (host, request, token) => Sink(host).DeviceEventOccurredAsync(request.SourceId, request.Event, request.RawPayload, request.ObservedAtUtc, token));
    }

    private static IDeviceEventSink Sink(NativeHost host) => host.Services.DeviceEvents;

    private static Task ReportStateAsync(IDeviceEventSink sink, DeviceStateRequest request, CancellationToken cancellationToken)
    {
        if (request.State is { } state)
        {
            var reported = request.ReportedKeys is { } keys ? state with { ReportedKeys = keys.ToHashSet(StringComparer.Ordinal) } : state;
            return sink.DeviceStateChangedAsync(request.SourceId, reported, request.RawPayload, cancellationToken);
        }

        return request.RawPayload is { } raw
            ? sink.DeviceStateChangedAsync(request.SourceId, raw, cancellationToken)
            : throw new ArgumentException("A state needs 'state' or 'rawPayload'.");
    }
}
