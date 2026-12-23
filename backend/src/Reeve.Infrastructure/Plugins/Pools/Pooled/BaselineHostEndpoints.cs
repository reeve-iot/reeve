using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class BaselineHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{

    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(handlers, replicaId, BaselineTargets.Audit, json.AuditRequest, empty, request => request.InstanceId, WriteAuditAsync);
        endpoints.Handle(handlers, replicaId, BaselineTargets.DeviceEvent, json.DeviceEventRequest, empty, request => request.InstanceId, ReportDeviceEventAsync, faultOf: UnansweredByTheDatabase);
        endpoints.Handle(handlers, replicaId, BaselineTargets.RaiseIssue, json.RaiseIssueRequest, empty, request => request.InstanceId, RaiseIssueAsync);
        endpoints.Handle(handlers, replicaId, BaselineTargets.ClearIssue, json.ClearIssueRequest, empty, request => request.InstanceId, ClearIssueAsync);
        endpoints.Handle(handlers, replicaId, BaselineTargets.Protect, json.ProtectRequest, json.ProtectResponse, request => request.InstanceId, ProtectAsync);
        endpoints.Handle(handlers, replicaId, BaselineTargets.Unprotect, json.ProtectRequest, json.ProtectResponse, request => request.InstanceId, UnprotectAsync);
    }

    private static async Task<PoolEmpty> WriteAuditAsync(PooledBinding binding, AuditRequest request, CancellationToken cancellationToken)
    {
        await binding.HostServices.AuditSink
            .WriteAsync(request.Action, request.EntityType, request.EntityId, request.ActorUserId, request.Metadata, cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    // The pool keeps a report that ends with this code and sends it again.
    private static PoolCallException? UnansweredByTheDatabase(Exception exception) =>
        DeviceIngestQueue.IsTransientStoreFailure(exception, CancellationToken.None)
            ? new PoolCallException(PoolCallCodes.SessionEnded, "The database did not take the device report.")
            : null;

    private static async Task<PoolEmpty> ReportDeviceEventAsync(PooledBinding binding, DeviceEventRequest request, CancellationToken cancellationToken)
    {
        var events = binding.HostServices.DeviceEvents;
        var source = request.DeviceSourceId;
        await (request.Kind switch
        {
            DeviceEventRequest.Discovered => events.DeviceDiscoveredAsync(request.Device ?? throw Missing(request, nameof(request.Device)), cancellationToken),
            DeviceEventRequest.Removed => events.DeviceRemovedAsync(source, cancellationToken),
            DeviceEventRequest.RawState => ReportRawStateAsync(events, source, request.StateJson ?? throw Missing(request, nameof(request.StateJson)), request.ObservedAtUtc, cancellationToken),
            DeviceEventRequest.State => events.DeviceStateChangedAsync(source, ReadCanonical(request), request.RawPayload, cancellationToken),
            DeviceEventRequest.Capabilities => events.DeviceCapabilitiesChangedAsync(source, request.Descriptor ?? throw Missing(request, nameof(request.Descriptor)), cancellationToken),
            DeviceEventRequest.Availability => events.DeviceAvailabilityChangedAsync(source, request.Online ?? throw Missing(request, nameof(request.Online)), cancellationToken),
            DeviceEventRequest.Occurred => events.DeviceEventOccurredAsync(source, request.Event ?? throw Missing(request, nameof(request.Event)), request.RawPayload, request.ObservedAtUtc, cancellationToken),
            _ => throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The device event kind '{request.Kind}' is unknown."),
        }).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static Task ReportRawStateAsync(IDeviceEventSink events, string source, string stateJson, DateTimeOffset? observedAtUtc, CancellationToken cancellationToken) =>
        observedAtUtc is not null && events is ISourceTimedDeviceStateSink timed
            ? timed.DeviceStateChangedAsync(source, stateJson, observedAtUtc, cancellationToken)
            : events.DeviceStateChangedAsync(source, stateJson, cancellationToken);

    private static async Task<PoolEmpty> RaiseIssueAsync(PooledBinding binding, RaiseIssueRequest request, CancellationToken cancellationToken)
    {
        var report = new IssueReport
        {
            Code = request.Code,
            Severity = request.Severity,
            Message = request.Message,
            FixHint = request.FixHint,
            RepairFlowId = request.RepairFlowId,
            Metadata = PoolJsonValues.ToClr(request.Metadata),
            Subject = request.Subject,
            DocsUrl = request.DocsUrl,
        };
        await binding.HostServices.IssueRegistry.RaiseIssueAsync(report, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<PoolEmpty> ClearIssueAsync(PooledBinding binding, ClearIssueRequest request, CancellationToken cancellationToken)
    {
        await binding.HostServices.IssueRegistry.ClearIssueAsync(request.Code, request.Subject, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static Task<ProtectResponse> ProtectAsync(PooledBinding binding, ProtectRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new ProtectResponse(binding.HostServices.DataProtector.Protect(request.Data)));

    private static Task<ProtectResponse> UnprotectAsync(PooledBinding binding, ProtectRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new ProtectResponse(binding.HostServices.DataProtector.Unprotect(request.Data)));

    private static CanonicalDevice ReadCanonical(DeviceEventRequest request)
    {
        var wire = request.CanonicalState ?? throw Missing(request, nameof(request.CanonicalState));
        try
        {
            return PoolCanonicalStates.FromWire(wire);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new PoolCallException(PluginCallCodes.ValueNotCarried, $"The {wire.Type} state cannot be read: {exception.Message}");
        }
    }

    private static PoolCallException Missing(DeviceEventRequest request, string member) =>
        new(PoolCallCodes.MalformedRequest, $"The device event of kind '{request.Kind}' carries no {member}.");
}
