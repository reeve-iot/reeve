using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Controllers;

internal interface ICameraSignalTransport
{
    ValueTask SendAsync(string message, CancellationToken cancellationToken);

    ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken);
}

internal sealed partial class CameraWebRtcRelay(
    ILogger logger, TimeSpan? keepAliveEvery = null, TimeSpan? outcomeGrace = null,
    TimeProvider? timeProvider = null) : ICameraSignalSink
{
    private static readonly TimeSpan DefaultOutcomeGrace = TimeSpan.FromSeconds(5);

    private const int SignalBacklog = 256;

    private static readonly TimeSpan DefaultKeepAlive = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan SessionCloseDeadline = TimeSpan.FromSeconds(10);

    private readonly TimeSpan keepAlive = keepAliveEvery ?? DefaultKeepAlive;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private readonly Channel<CameraSignal> fromCamera = Channel.CreateBounded<CameraSignal>(
        new BoundedChannelOptions(SignalBacklog)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });


    public async Task RunAsync(
        ICameraWebRtcSession session,
        ICameraSignalTransport transport,
        CancellationToken cancellationToken,
        ViewerIceServers? viewerIceServers = null)
    {
        using var negotiating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hostEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await transport.SendAsync(CameraSignalCodec.FormatIceServers(viewerIceServers), negotiating.Token)
                .ConfigureAwait(false);

            var fromViewer = FromViewerAsync(session, transport, viewerIceServers, hostEnded.Task, negotiating.Token);
            var toViewer = ToViewerAsync(transport, hostEnded, negotiating.Token);

            var first = await Task.WhenAny(fromViewer, toViewer).ConfigureAwait(false);
            if (first == toViewer && hostEnded.Task.IsCompleted && !cancellationToken.IsCancellationRequested
                && viewerIceServers?.IsConfigured == true && session is IMediaPlaneViewerSession)
            {
                await AwaitOutcomeAsync(fromViewer, negotiating.Token).ConfigureAwait(false);
            }
            await negotiating.CancelAsync().ConfigureAwait(false);
            await JoinAsync(fromViewer, toViewer).ConfigureAwait(false);
        }
        finally
        {
            await SwallowAsync(() => negotiating.CancelAsync(), "cancelling").ConfigureAwait(false);
            fromCamera.Writer.TryComplete();
            await SwallowAsync(
                    () => session.DisposeAsync().AsTask().WaitAsync(SessionCloseDeadline, CancellationToken.None), "session close")
                .ConfigureAwait(false);
        }
    }

    public async ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        try
        {
            await fromCamera.Writer.WriteAsync(signal, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task AwaitOutcomeAsync(Task fromViewer, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAny(fromViewer, Task.Delay(outcomeGrace ?? DefaultOutcomeGrace, clock, cancellationToken))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FromViewerAsync(
        ICameraWebRtcSession session, ICameraSignalTransport transport, ViewerIceServers? viewerIceServers,
        Task hostEnded, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (message is null)
            {
                return;
            }

            if (HandleViewerOutcome(message, session, viewerIceServers, hostEnded) is { } endsLoop)
            {
                if (endsLoop)
                {
                    return;
                }

                continue;
            }

            if (hostEnded.IsCompleted)
            {
                continue;
            }

            var signal = CameraSignalCodec.Parse(message);
            if (signal is null)
            {
                logger.LogDebug("Dropped an unreadable camera signalling message.");
                continue;
            }

            await session.SendAsync(signal, cancellationToken).ConfigureAwait(false);
            if (signal.Kind == CameraSignalKind.End)
            {
                return;
            }
        }
    }

    private static bool? HandleViewerOutcome(string message, ICameraWebRtcSession session, ViewerIceServers? viewerIceServers, Task hostEnded)
    {
        if (CameraSignalCodec.ParseOutcome(message) is not { } outcome)
        {
            return null;
        }

        if (viewerIceServers?.IsConfigured == true
            && session is IMediaPlaneViewerSession mediaPlane)
        {
            mediaPlane.ReceiveViewerOutcome(outcome);
        }

        return hostEnded.IsCompleted;
    }

    private async Task ToViewerAsync(
        ICameraSignalTransport transport, TaskCompletionSource hostEnded, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(keepAlive);

            try
            {
                if (!await fromCamera.Reader.WaitToReadAsync(idle.Token).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await transport.SendAsync(CameraSignalCodec.KeepAlive, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            while (fromCamera.Reader.TryRead(out var signal))
            {
                await transport.SendAsync(CameraSignalCodec.Format(signal), cancellationToken)
                    .ConfigureAwait(false);

                if (signal.Kind == CameraSignalKind.End)
                {
                    hostEnded.TrySetResult();
                    return;
                }
            }
        }
    }

    private static async Task JoinAsync(params Task[] tasks)
    {
        Exception? failure = null;

        foreach (var task in tasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task SwallowAsync(Func<Task> step, string what)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogTeardownStepFailed(logger, exception, what);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera signalling teardown step {Step} failed.")]
    private static partial void LogTeardownStepFailed(ILogger logger, Exception exception, string step);
}
