using System.Net.Http;

namespace Reeve.Infrastructure.Security;

public sealed class EgressAttributionHandler : DelegatingHandler
{
    private readonly string _subsystemTag;
    private readonly IBlockedEgressRecorder _recorder;
    private readonly OpenEgressAlerts _openAlerts;

    public EgressAttributionHandler(string subsystemTag, IBlockedEgressRecorder recorder, OpenEgressAlerts openAlerts)
    {
        _subsystemTag = subsystemTag ?? throw new ArgumentNullException(nameof(subsystemTag));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _openAlerts = openAlerts ?? throw new ArgumentNullException(nameof(openAlerts));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.RequestUri is { } uri) _openAlerts.CallAllowed(_subsystemTag, null, uri.IdnHost, uri.Port);
            return response;
        }
        catch (Exception exception) when (FindSsrfBlock(exception) is { } ex)
        {
            _recorder.Record(new BlockedEgressSignal(
                Host: ex.Host,
                Port: ex.Port,
                Scheme: request.RequestUri?.Scheme,
                ResolvedIp: ex.ResolvedIp?.ToString(),
                Reason: ex.Reason.ToString(),
                Subsystem: _subsystemTag,
                PluginTypeId: null,
                PluginInstanceId: null,
                WorkflowExecutionId: null,
                ActorUserId: null));
            throw;
        }
        catch (Reeve.Egress.RedirectRefusedException refused)
        {
            _recorder.Record(new BlockedEgressSignal(
                Host: refused.Target.IdnHost,
                Port: refused.Target.Port,
                Scheme: refused.Target.Scheme,
                ResolvedIp: null,
                Reason: Reeve.Egress.RedirectRefusedException.ReasonCode,
                Subsystem: _subsystemTag,
                PluginTypeId: null,
                PluginInstanceId: null,
                WorkflowExecutionId: null,
                ActorUserId: null));
            throw;
        }
    }

    private static SsrfBlockedException? FindSsrfBlock(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is SsrfBlockedException block) return block;
        }

        return null;
    }
}
