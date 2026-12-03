using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class BaselineHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{

    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(session, replicaId, BaselineTargets.Log, json.LogBatch, empty, request => request.InstanceId, WriteLogAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.Audit, json.AuditRequest, empty, request => request.InstanceId, WriteAuditAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.DeviceEvent, json.DeviceEventRequest, empty, request => request.InstanceId, ReportDeviceEventAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.RaiseIssue, json.RaiseIssueRequest, empty, request => request.InstanceId, RaiseIssueAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.ClearIssue, json.ClearIssueRequest, empty, request => request.InstanceId, ClearIssueAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.Protect, json.ProtectRequest, json.ProtectResponse, request => request.InstanceId, ProtectAsync);
        endpoints.Handle(session, replicaId, BaselineTargets.Unprotect, json.ProtectRequest, json.ProtectResponse, request => request.InstanceId, UnprotectAsync);
    }

    private static Task<PoolEmpty> WriteLogAsync(PooledBinding binding, LogBatch request, CancellationToken cancellationToken)
    {
        var logger = binding.HostServices.Logger;
        foreach (var entry in request.Entries)
        {
            if (!Enum.IsDefined((LogLevel)entry.Level))
            {
                throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The log level {entry.Level} is not defined.");
            }
        }

        foreach (var entry in request.Entries)
        {
            var text = PoolCallLimits.CutTo(entry.Message, LogWireLimits.MaxTextLength);
            var message = entry.Exception is null ? text : text + Environment.NewLine + PoolCallLimits.CutTo(entry.Exception, LogWireLimits.MaxTextLength);
            var eventName = entry.EventName is null ? null : PoolCallLimits.CutTo(entry.EventName, LogWireLimits.MaxEventNameLength);
            logger.Log((LogLevel)entry.Level, new EventId(entry.EventId, eventName), message, null, static (state, _) => state);
        }

        if (request.Dropped > 0)
        {
            LogDropped(logger, request.Dropped);
        }

        return Task.FromResult(new PoolEmpty());
    }

    private static async Task<PoolEmpty> WriteAuditAsync(PooledBinding binding, AuditRequest request, CancellationToken cancellationToken)
    {
        await binding.HostServices.AuditSink
            .WriteAsync(request.Action, request.EntityType, request.EntityId, request.ActorUserId, request.Metadata, cancellationToken)
            .ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<PoolEmpty> ReportDeviceEventAsync(PooledBinding binding, DeviceEventRequest request, CancellationToken cancellationToken)
    {
        var events = binding.HostServices.DeviceEvents;
        var source = request.DeviceSourceId;
        await (request.Kind switch
        {
            DeviceEventRequest.Discovered => events.DeviceDiscoveredAsync(request.Device ?? throw Missing(request, nameof(request.Device)), cancellationToken),
            DeviceEventRequest.Removed => events.DeviceRemovedAsync(source, cancellationToken),
            DeviceEventRequest.RawState => events.DeviceStateChangedAsync(source, request.StateJson ?? throw Missing(request, nameof(request.StateJson)), cancellationToken),
            DeviceEventRequest.State => events.DeviceStateChangedAsync(source, ReadCanonical(request), request.RawPayload, cancellationToken),
            DeviceEventRequest.Capabilities => events.DeviceCapabilitiesChangedAsync(source, request.Descriptor ?? throw Missing(request, nameof(request.Descriptor)), cancellationToken),
            DeviceEventRequest.Availability => events.DeviceAvailabilityChangedAsync(source, request.Online ?? throw Missing(request, nameof(request.Online)), cancellationToken),
            DeviceEventRequest.Occurred => events.DeviceEventOccurredAsync(source, request.Event ?? throw Missing(request, nameof(request.Event)), request.RawPayload, request.ObservedAtUtc, cancellationToken),
            _ => throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The device event kind '{request.Kind}' is unknown."),
        }).ConfigureAwait(false);
        return new PoolEmpty();
    }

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin dropped {Dropped} log entries before they reached the backend.")]
    private static partial void LogDropped(ILogger logger, int dropped);
}
