using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed record MediaPlaneIngestNegotiation(
    string? AnswerSdp,
    ICameraWebRtcSession? Session,
    CameraEndReason Reason = CameraEndReason.Unknown,
    string? Detail = null);

public sealed class MediaPlaneIngestNegotiator(
    ICameraWebRtcSessionOpener opener,
    IOptions<CameraMediaPlaneOptions> options,
    ILogger<MediaPlaneIngestNegotiator> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<MediaPlaneIngestNegotiation> NegotiateAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        string offerSdp,
        CancellationToken cancellationToken)
    {
        var collector = new Collector();
        using var deadline = new CancellationTokenSource(options.Value.IngestBudget, clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        ICameraWebRtcSession? session = null;
        try
        {
            var opening = await opener.OpenAsync(
                    pluginInstanceId,
                    deviceSourceId,
                    new CameraWebRtcSessionOptions(),
                    collector,
                    budget.Token)
                .ConfigureAwait(false);

            if (opening.Session is null)
            {
                return new MediaPlaneIngestNegotiation(null, null, opening.Reason, opening.Detail);
            }

            session = opening.Session;
            await session
                .SendAsync(
                    new CameraSignal(CameraSignalKind.Offer, SdpOfferNarrowing.ForCamera(offerSdp)),
                    budget.Token)
                .ConfigureAwait(false);

            var answer = await collector.AnswerAsync(options.Value.IngestCandidateGrace, clock, budget.Token)
                .ConfigureAwait(false);

            if (answer is null)
            {
                await AbandonAsync(session, deviceSourceId).ConfigureAwait(false);
                return new MediaPlaneIngestNegotiation(null, null, collector.EndReason, collector.EndDetail);
            }

            return new MediaPlaneIngestNegotiation(
                SdpCandidateSplice.Merge(answer, collector.Candidates), session);
        }
        catch (Exception failure)
        {
            var planeLeft = failure is OperationCanceledException && cancellationToken.IsCancellationRequested;
            if (!planeLeft && failure is not OperationCanceledException)
            {
                logger.LogWarning(failure, "The negotiation for {SourceId} failed on the way to the camera.", deviceSourceId);
            }

            if (session is not null)
            {
                await AbandonAsync(session, deviceSourceId).ConfigureAwait(false);
            }

            if (planeLeft)
            {
                throw;
            }

            return new MediaPlaneIngestNegotiation(null, null, CameraEndReason.Timeout, null);
        }
    }

    private async Task AbandonAsync(ICameraWebRtcSession session, string deviceSourceId)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The abandoned negotiation for {SourceId} would not close.", deviceSourceId);
        }
    }

    private sealed class Collector : ICameraSignalSink
    {
        private readonly TaskCompletionSource<string?> answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock gate = new();
        private readonly List<CameraSignal> candidates = [];

        public CameraEndReason EndReason { get; private set; } = CameraEndReason.Timeout;

        public string? EndDetail { get; private set; }

        public IReadOnlyList<CameraSignal> Candidates
        {
            get
            {
                lock (gate)
                {
                    return candidates.ToArray();
                }
            }
        }

        public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            switch (signal.Kind)
            {
                case CameraSignalKind.Answer:
                    answered.TrySetResult(signal.Sdp);
                    break;

                case CameraSignalKind.Candidate when string.IsNullOrWhiteSpace(signal.Candidate):
                    complete.TrySetResult();
                    break;

                case CameraSignalKind.Candidate:
                    lock (gate)
                    {
                        candidates.Add(signal);
                    }

                    break;

                case CameraSignalKind.End:
                    EndReason = signal.EndReason;
                    EndDetail = signal.Reason;
                    answered.TrySetResult(null);
                    break;

                case CameraSignalKind.Offer:
                default:
                    break;
            }

            return ValueTask.CompletedTask;
        }

        public async Task<string?> AnswerAsync(TimeSpan grace, TimeProvider clock, CancellationToken cancellationToken)
        {
            string? answer;
            try
            {
                answer = await answered.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (answer is not null)
            {
                await Task.WhenAny(complete.Task, Task.Delay(grace, clock, cancellationToken)).ConfigureAwait(false);
            }

            return answer;
        }
    }
}
