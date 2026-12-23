using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Metrics;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed record LinkedServices(
    IPoolCaller Host,
    IInstanceCalls Instances,
    IPoolOutputs Outputs,
    IReplicaView Replicas,
    IBindingHomes Homes,
    ILoggerFactory Loggers);

internal sealed partial class PoolLinkReceiver : ILinkReceiver, IDisposable
{
    private static readonly LogLevel[] Levels = [LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical];

    private readonly LinkedServices services;
    private readonly string build;
    private readonly EnvelopeDispatcher dispatcher;
    private readonly TaskCompletionSource<LinkHello> hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Guid, IDisposable> loans = new();
    private readonly PluginMeasurements measurements = new();

    public PoolLinkReceiver(LinkedServices services, TimeProvider clock, string? build = null)
    {
        this.services = services;
        this.build = build ?? PoolBuild.Current;
        var handlers = new PoolHandlerRegistry();
        handlers.Handle(LinkTargets.Hello, LinkJson.Default.LinkHello, LinkJson.Default.LinkWelcome, (request, _, _) => Task.FromResult(Welcome(request)));
        handlers.Handle(LinkTargets.InstanceCall, LinkJson.Default.LinkInstanceCall, JsonInfo, (request, _, token) => services.Instances.CallAsync(request.InstanceId, request.Target, request.Request, JsonInfo, JsonInfo, request.Deadline, token));
        handlers.Handle(LinkTargets.Outputs, LinkJson.Default.LinkOutputsRequest, LinkJson.Default.IReadOnlyListPoolOutput, (request, _, token) => services.Outputs.ListAsync(request.PluginTypeId, token));
        handlers.Handle(LinkTargets.Replicas, PoolProtocolJson.Default.PoolEmpty, LinkJson.Default.LinkReplicaList, (_, _, _) => Task.FromResult(LinkReplicaList.Of(services.Replicas)));
        handlers.Handle(LinkTargets.Home, LinkJson.Default.LinkHomeRequest, LinkJson.Default.LinkHome, async (request, _, token) => new LinkHome(await services.Homes.HomeAsync(request.BindingId, token).ConfigureAwait(false)));
        handlers.Handle(LinkTargets.Measurements, PoolPluginJson.Default.MetricsReport, PoolProtocolJson.Default.PoolEmpty, (report, _, _) => Task.FromResult(Record(report)));
        handlers.Seal();
        dispatcher = new EnvelopeDispatcher(handlers, clock, services.Loggers.CreateLogger<PoolLinkReceiver>());
    }

    public Task<LinkHello> Hello => hello.Task;

    private static JsonTypeInfo<JsonElement> JsonInfo => LinkJson.Default.JsonElement;

    public Task<EnvelopeOutcome> CallAsync(LinkCall call, CancellationToken cancellationToken) =>
        call.Context.Target.StartsWith(LinkTargets.PoolPrefix, StringComparison.Ordinal)
            ? dispatcher.RunAsync(call.Context, call.Payload, call.Options.Deadline, cancellationToken)
            : CallHostAsync(call, cancellationToken);

    public void Post(PoolRequestContext context, ReadOnlyMemory<byte> payload)
    {
        switch (context.Target)
        {
            case LinkTargets.Log:
                Write(Read(payload, LinkJson.Default.LinkLogLine));
                break;
            case LinkTargets.Lend:
                var loan = Read(payload, LinkJson.Default.LinkLoan);
                loans[loan.LoanId] = services.Homes.Lend(loan.BindingId, loan.HomeReplicaId, loan.Incarnation);
                break;
            case LinkTargets.Return:
                if (loans.TryRemove(Read(payload, LinkJson.Default.LinkReturn).LoanId, out var returned))
                {
                    returned.Dispose();
                }

                break;
            default:
                throw new InvalidOperationException($"The pool takes no message for {context.Target}.");
        }
    }

    public void Dispose()
    {
        foreach (var loanId in loans.Keys)
        {
            if (loans.TryRemove(loanId, out var loan))
            {
                loan.Dispose();
            }
        }

        measurements.Dispose();
        hello.TrySetException(new PoolCallException(PoolCallCodes.SessionEnded, "The plugin process ended before it was ready."));
    }

    private static T Read<T>(ReadOnlyMemory<byte> payload, JsonTypeInfo<T> info) =>
        JsonSerializer.Deserialize(payload.Span, info) ?? throw new JsonException("The payload is empty.");

    private async Task<EnvelopeOutcome> CallHostAsync(LinkCall call, CancellationToken cancellationToken) =>
        new EnvelopeOutcome.Ok(PoolPayload.Bytes(await services.Host.CallAsync(call.Context.Target, PoolPayload.Element(call.Payload), JsonInfo, JsonInfo, call.Options, cancellationToken).ConfigureAwait(false)));

    private PoolEmpty Record(MetricsReport report)
    {
        measurements.Record(report);
        return new PoolEmpty();
    }

    private LinkWelcome Welcome(LinkHello request)
    {
        if (!string.Equals(request.Build, build, StringComparison.Ordinal))
        {
            var other = new PoolCallException(PluginCallCodes.AssemblyNotLoadable, $"The plugin runs with a libreeve of another build ({PoolBuild.Printable(request.Build)}); it must not bring its own library.");
            hello.TrySetException(other);
            throw other;
        }

        if (request.Refusal is { } refusal)
        {
            hello.TrySetException(new PoolCallException(PluginCallCodes.DeclarationMismatch, refusal));
        }
        else
        {
            hello.TrySetResult(request);
        }

        var logger = services.Loggers.CreateLogger("Reeve");
        return new LinkWelcome(Levels.FirstOrDefault(logger.IsEnabled, LogLevel.None), LinkReplicaList.Of(services.Replicas));
    }

    private void Write(LinkLogLine line)
    {
        var logger = services.Loggers.CreateLogger(line.Category);
        if (line.Exception is null)
        {
            LogLine(logger, line.Level, line.Message);
        }
        else
        {
            LogLineWithException(logger, line.Level, line.Message, line.Exception);
        }
    }

    [LoggerMessage(Message = "{PluginMessage}")]
    private static partial void LogLine(ILogger logger, LogLevel level, string pluginMessage);

    [LoggerMessage(Message = "{PluginMessage}\n{PluginException}")]
    private static partial void LogLineWithException(ILogger logger, LogLevel level, string pluginMessage, string pluginException);
}
