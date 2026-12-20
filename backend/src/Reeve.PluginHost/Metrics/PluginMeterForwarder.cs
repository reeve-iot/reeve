using System.Diagnostics.Metrics;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Metrics;

internal sealed partial class PluginMeterForwarder : IAsyncDisposable
{
    private const int LoggedNameLength = 512;

    private readonly IPoolCaller caller;
    private readonly IHostObservers observers;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly MeterReportBuilder builder;
    private readonly CancellationTokenSource stopping = new();
    private MeterListener? listener;
    private Task loop = Task.CompletedTask;
    private int lastFailedCallbacks;
    private int failedRounds;
    private bool homeUnreadable;
    private string? failingWith;
    private MetricsHomeId? declaredAt;

    public PluginMeterForwarder(IPoolCaller caller, IHostObservers observers, TimeProvider timeProvider, ILogger logger, MeterReportBuilder? builder = null)
    {
        this.builder = builder ?? new MeterReportBuilder();
        this.caller = caller;
        this.observers = observers;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public Task Stopped => loop;

    public void Start()
    {
        var created = new MeterListener
        {
            InstrumentPublished = Publish,
            MeasurementsCompleted = Complete,
        };
        Listen<byte>(created);
        Listen<short>(created);
        Listen<int>(created);
        ListenLong(created);
        Listen<float>(created);
        Listen<double>(created);
        Listen<decimal>(created);
        listener = created;
        created.Start();
        loop = InstanceLoops.Run(RunAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        listener?.Dispose();
        try
        {
            await loop.ConfigureAwait(false);
        }
        finally
        {
            stopping.Dispose();
        }
    }

    private void ListenLong(MeterListener target) =>
        target.SetMeasurementEventCallback<long>((_, measurement, tags, state) =>
        {
            if (measurement > MetricsWireLimits.MaxExactInteger || measurement < -MetricsWireLimits.MaxExactInteger)
            {
                if (state is InstrumentState)
                {
                    builder.CountDropped(1);
                }

                return;
            }

            Measure(state, measurement, tags);
        });

    private void Listen<T>(MeterListener target)
        where T : struct, INumber<T> =>
        target.SetMeasurementEventCallback<T>((_, measurement, tags, state) => Measure(state, double.CreateTruncating(measurement), tags));

    private void Measure(object? state, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (state is not InstrumentState instrument)
        {
            return;
        }

        try
        {
            builder.Record(instrument, value, tags);
        }
        catch (Exception)
        {
            builder.CountDropped(1);
        }
    }

    private void Publish(Instrument instrument, MeterListener source)
    {
        try
        {
            var admission = builder.Admit(instrument);
            if (admission.State is { } state)
            {
                source.EnableMeasurementEvents(instrument, state);
            }
            else if (admission.Refusal is { } refusal)
            {
                LogInstrumentRefused(
                    logger,
                    PoolCallLimits.CutTo(instrument.Name, LoggedNameLength),
                    PoolCallLimits.CutTo(instrument.Meter.Name, LoggedNameLength),
                    refusal);
            }
        }
        catch (Exception exception)
        {
            LogInstrumentFailed(logger, exception);
        }
    }

    private void Complete(Instrument instrument, object? state)
    {
        if (state is not InstrumentState completed)
        {
            return;
        }

        try
        {
            builder.Complete(completed);
        }
        catch (Exception exception)
        {
            LogInstrumentFailed(logger, exception);
        }
    }

    private async Task RunAsync()
    {
        var token = stopping.Token;
        using var timer = new PeriodicTimer(MetricsWireLimits.FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var target = await ResolveHomeAsync(token).ConfigureAwait(false);
                if (target is null)
                {
                    continue;
                }

                PollObservableInstruments();
                if (!await SendAsync(builder.Take(), target.Value.ReplicaId, token).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogLoopFailed(logger, exception);
        }
    }

    private async Task<MetricsHomeId?> ResolveHomeAsync(CancellationToken token)
    {
        IReadOnlyDictionary<string, string>? live;
        try
        {
            live = await observers.IncarnationsAsync(token).ConfigureAwait(false);
            if (homeUnreadable)
            {
                homeUnreadable = false;
                LogHomeReadable(logger);
            }
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (!homeUnreadable)
            {
                homeUnreadable = true;
                LogHomeUnreadable(logger, exception.Message);
            }

            return null;
        }

        if (live is null || MetricsHome.Choose(live, declaredAt) is not { } chosen)
        {
            return null;
        }

        if (declaredAt != chosen)
        {
            builder.ResetDeclarations();
            declaredAt = chosen;
        }

        return chosen;
    }

    private void PollObservableInstruments()
    {
        var failed = 0;
        Exception? failure = null;
        try
        {
            listener!.RecordObservableInstruments();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (Exception exception)
        {
            failure = exception;
            failed = exception is AggregateException aggregate ? aggregate.InnerExceptions.Count : 1;
        }

        if (failed > 0)
        {
            failedRounds++;
            if (failed != lastFailedCallbacks)
            {
                LogObservableFailed(logger, failed, failure!);
            }
        }
        else
        {
            if (failedRounds == 1)
            {
                LogObservableRecoveredAfterOneRound(logger);
            }
            else if (failedRounds > 1)
            {
                LogObservableRecovered(logger, failedRounds);
            }

            failedRounds = 0;
        }

        lastFailedCallbacks = failed;
    }

    private async Task<bool> SendAsync(MeterFlush flush, string homeReplicaId, CancellationToken token)
    {
        var options = new PoolCallOptions(Deadline: PoolDeadlines.Call, Owner: PoolOwners.Metrics, Route: new PoolRoute.Replica(homeReplicaId));
        while (flush.NextReport() is { } report)
        {
            try
            {
                await caller.CallAsync(
                    MetricsTargets.Report,
                    report.Wire,
                    PoolPluginJson.Default.MetricsReport,
                    PoolProtocolJson.Default.PoolEmpty,
                    options,
                    token).ConfigureAwait(false);
                MeterFlush.Answered(report);
                if (failingWith is not null)
                {
                    failingWith = null;
                    LogReportsDelivered(logger);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                if (exception is ObjectDisposedException)
                {
                    return false;
                }

                flush.Failed(report);
                var failure = exception is PoolCallException call ? call.Code : exception.GetType().Name;
                if (failure != failingWith)
                {
                    failingWith = failure;
                    if (exception is PoolCallException)
                    {
                        LogReportFailed(logger, failure);
                    }
                    else
                    {
                        LogReportFaulted(logger, exception);
                    }
                }
            }
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool cannot read the live backend replicas from its registry, so plugin metrics are not reported until it can: {Reason}")]
    private static partial void LogHomeUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool reads the live backend replicas for plugin metrics again.")]
    private static partial void LogHomeReadable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instrument {Instrument} of the meter {Meter} is not collected: {Reason}.")]
    private static partial void LogInstrumentRefused(ILogger logger, string instrument, string meter, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An instrument of a plugin meter could not be handled and is not collected.")]
    private static partial void LogInstrumentFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Failed} observable instrument callbacks failed during the flush; the other callbacks are reported.")]
    private static partial void LogObservableFailed(ILogger logger, int failed, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The observable instrument callbacks ran without a failure again after 1 round with failures.")]
    private static partial void LogObservableRecoveredAfterOneRound(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The observable instrument callbacks ran without a failure again after {Rounds} rounds with failures.")]
    private static partial void LogObservableRecovered(ILogger logger, int rounds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A metrics report was not delivered: {Code}. Its measurements are counted as dropped.")]
    private static partial void LogReportFailed(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Metrics reports are delivered again.")]
    private static partial void LogReportsDelivered(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A metrics report was not delivered because of an unexpected error. Its measurements are counted as dropped.")]
    private static partial void LogReportFaulted(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The plugin metrics loop failed and reports no more measurements.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);
}
