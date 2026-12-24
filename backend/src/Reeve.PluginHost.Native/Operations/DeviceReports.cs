using Reeve.PluginAbstractions;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class DeviceReportOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        Report(operations, NativeOperations.DeviceDiscovered, (sink, request, token) => sink.DeviceDiscoveredAsync(request.Device, token));
        Report(operations, NativeOperations.DeviceRemoved, (sink, request, token) => sink.DeviceRemovedAsync(request.SourceId, token));
        Report(operations, NativeOperations.DeviceState, ReportStateAsync);
        Report(operations, NativeOperations.DeviceCapabilities, (sink, request, token) => sink.DeviceCapabilitiesChangedAsync(request.SourceId, request.Descriptor, token));
        Report(operations, NativeOperations.DeviceAvailability, (sink, request, token) => sink.DeviceAvailabilityChangedAsync(request.SourceId, request.Online, token));
        Report(operations, NativeOperations.DeviceEvent, (sink, request, token) => sink.DeviceEventOccurredAsync(request.SourceId, request.Event, request.RawPayload, request.ObservedAtUtc, token));
    }

    private static void Report<TRequest>(OperationRegistry operations, NativeOperation<TRequest, Empty> operation, Func<IDeviceEventSink, TRequest, CancellationToken, Task> report)
        where TRequest : class =>
        operations.Handle(operation, (host, request, token) =>
            host.Scope == NativeScopes.Type && !host.IsOfRepairFlow
                ? throw new NativeFailure(NativeErrorCodes.WrongScope, $"The operation {operation.Name} needs an instance. Without one only a repair flow can use it.")
                : report(host.Services.DeviceEvents, request, token));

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
