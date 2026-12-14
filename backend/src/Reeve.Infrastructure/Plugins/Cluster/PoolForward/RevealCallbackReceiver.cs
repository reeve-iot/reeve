using System.Text.Json;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class RevealCallbackReceiver(IPooledBlockReveal reveal, Func<string?, bool> answerFits) : IPoolCallbackReceiver
{
    public async Task<string?> ReceiveAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var answer = await AnswerAsync(body, cancellationToken).ConfigureAwait(false);
        var written = PoolTypeForwardWire.WriteRevealAnswer(answer);
        return answerFits(written) ? written : PoolTypeForwardWire.WriteRevealAnswer(TooLarge());
    }

    public Task EndAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task<RevealCallbackAnswer> AnswerAsync(JsonElement body, CancellationToken cancellationToken)
    {
        try
        {
            var request = PoolTypeForwardWire.ReadRevealRequest(body);
            var values = await reveal.RevealAsync(request.Input, cancellationToken).ConfigureAwait(false);
            return new RevealCallbackAnswer(values, null, null, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Fault(exception);
        }
    }

    private static RevealCallbackAnswer Fault(Exception exception)
    {
        var message = PoolCallLimits.CutMessage(exception.Message);
        if (exception is JsonException)
        {
            return new RevealCallbackAnswer(null, PoolCallCodes.MalformedRequest, message, false);
        }

        if (exception is IWorkflowCodedException coded && CodeOf(coded) is { } code)
        {
            return new RevealCallbackAnswer(null, code, message, true);
        }

        var fault = HostFaultMapping.ToCallException(exception);
        return new RevealCallbackAnswer(null, fault.Code, PoolCallLimits.CutMessage(fault.Message), false);
    }

    private static string? CodeOf(IWorkflowCodedException exception)
    {
        try
        {
            return string.IsNullOrWhiteSpace(exception.Code) ? null : exception.Code;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static RevealCallbackAnswer TooLarge() =>
        new(null, PoolCallCodes.ResponseTooLarge, "The revealed values do not fit in the replica relay, which carries less than a call made on the host of the pool.", false);
}
