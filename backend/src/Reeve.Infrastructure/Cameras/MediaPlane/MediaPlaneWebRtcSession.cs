using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

internal sealed partial class MediaPlaneWebRtcSession(
    string path,
    MediaPlaneWhepClient whep,
    ICameraSignalSink sink,
    ILogger logger,
    Func<CancellationToken, Task<bool>> couldFallBack,
    Func<CancellationToken, Task<CameraWebRtcOpening>> fallback,
    IViewerNegotiationRecorder recorder,
    ISystemClock clock,
    TimeSpan? fallbackCloseDeadline = null) : ICameraWebRtcSession, IMediaPlaneViewerSession
{
    private static readonly TimeSpan DefaultFallbackCloseDeadline = TimeSpan.FromSeconds(10);

    private readonly TimeSpan closeDeadline = fallbackCloseDeadline ?? DefaultFallbackCloseDeadline;
    private readonly Lock gate = new();
    private readonly DateTimeOffset startedAt = clock.UtcNow;
    private int _recorded;
    private Uri? _resource;
    private bool _offered;
    private bool _disposed;
    private ICameraWebRtcSession? _fellBackTo;
    private bool _viewerIceConfigured;
    private int _forwardedCandidates;
    private int _droppedInvalidViewerCandidates;
    private int _droppedNoResourceViewerCandidates;
    private int _droppedOverLimitViewerCandidates;
    private int _failedViewerCandidatePatches;
    private readonly List<(string Media, string? Mid)> _mediaSections = [];
    private string? _answerSdp;
    private readonly HashSet<IPAddress> _viewerSrflxAddresses = [];
    private ViewerIceOutcome? _outcome;

    public bool Answered => _answerSdp is not null;

    public ViewerIceOutcome? Outcome
    {
        get { lock (gate) return _outcome; }
    }

    public ViewerNetwork ViewerNetwork
    {
        get { lock (gate) return ViewerNetworkClassifier.Classify(_viewerSrflxAddresses, _answerSdp); }
    }

    public bool ViewerHasSrflx
    {
        get { lock (gate) return _viewerSrflxAddresses.Count > 0; }
    }

    public bool PlaneHasSrflx => ViewerNetworkClassifier.HasCandidateType(_answerSdp, "srflx");

    public bool PlaneHasPublicHost => ViewerNetworkClassifier.HasPublicHostCandidate(_answerSdp);

    public int DroppedInvalidViewerCandidates => Volatile.Read(ref _droppedInvalidViewerCandidates);

    public int DroppedNoResourceViewerCandidates => Volatile.Read(ref _droppedNoResourceViewerCandidates);

    public int DroppedOverLimitViewerCandidates => Volatile.Read(ref _droppedOverLimitViewerCandidates);

    public int FailedViewerCandidatePatches => Volatile.Read(ref _failedViewerCandidatePatches);

    public void ConfigureViewerIce(bool configured)
    {
        lock (gate)
        {
            _viewerIceConfigured = configured;
        }
    }

    public void ReceiveViewerOutcome(ViewerIceOutcome outcome)
    {
        lock (gate)
        {
            if (_viewerIceConfigured && _outcome is null)
            {
                _outcome = outcome;
            }
        }
    }

    public async ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default)
    {
        switch (signal.Kind)
        {
            case CameraSignalKind.Offer when !_offered && signal.Sdp is { Length: > 0 }:
                _offered = true;
                await OfferAsync(signal, cancellationToken).ConfigureAwait(false);
                return;

            case CameraSignalKind.Candidate:
                if (!IsSingleBoundedLine(signal.Candidate))
                {
                    Interlocked.Increment(ref _droppedInvalidViewerCandidates);
                    return;
                }

                if (FellBackTo() is { } direct)
                {
                    await direct.SendAsync(signal, cancellationToken).ConfigureAwait(false);
                }
                else if (IsViewerIceConfigured())
                {
                    await ForwardCandidateAsync(signal, cancellationToken).ConfigureAwait(false);
                }

                return;

            case CameraSignalKind.End:
                if (FellBackTo() is { } ending)
                {
                    await Swallow(() => ending.SendAsync(signal, cancellationToken)).ConfigureAwait(false);
                }

                await DisposeAsync().ConfigureAwait(false);
                return;

            default:
                return;
        }
    }

    private async Task OfferAsync(CameraSignal offer, CancellationToken cancellationToken)
    {
        var viewerSrflxAddresses = ParseOfferSdp(offer.Sdp!);
        var answered = await whep.OpenAsync(path, offer.Sdp!, cancellationToken).ConfigureAwait(false);
        if (answered is null)
        {
            await FallBackAsync(offer, cancellationToken).ConfigureAwait(false);
            return;
        }

        _resource = answered.Resource;
        _answerSdp = answered.Sdp;
        foreach (var address in viewerSrflxAddresses)
        {
            TryCollectViewerSrflx(address);
        }
        var answer = new CameraSignal(CameraSignalKind.Answer, Sdp: answered.Sdp)
        {
            Via = CameraAnswerVia.MediaPlane,
        };
        await sink.RaiseAsync(answer, cancellationToken).ConfigureAwait(false);
    }

    private bool IsViewerIceConfigured()
    {
        lock (gate)
        {
            return _viewerIceConfigured;
        }
    }

    private async Task ForwardCandidateAsync(CameraSignal signal, CancellationToken cancellationToken)
    {
        if (_resource is not { } resource)
        {
            Interlocked.Increment(ref _droppedNoResourceViewerCandidates);
            return;
        }

        if (!TryParseViewerCandidate(signal.Candidate, out var address, out var type)
            || !TryBuildCandidateFragment(_mediaSections, signal, out var fragment))
        {
            Interlocked.Increment(ref _droppedInvalidViewerCandidates);
            return;
        }

        if (Interlocked.Increment(ref _forwardedCandidates) > 50)
        {
            Interlocked.Decrement(ref _forwardedCandidates);
            Interlocked.Increment(ref _droppedOverLimitViewerCandidates);
            logger.LogDebug("Dropped a viewer candidate after the media-plane session limit.");
            return;
        }

        if (type == "srflx")
        {
            TryCollectViewerSrflx(address!);
        }

        if (!await whep.PatchCandidateAsync(resource, fragment, cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Increment(ref _failedViewerCandidatePatches);
        }
    }

    private List<IPAddress> ParseOfferSdp(string offerSdp)
    {
        string? media = null;
        string? mid = null;
        var viewerSrflxAddresses = new List<IPAddress>();
        var collectViewerCandidates = IsViewerIceConfigured();
        foreach (var line in offerSdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (media is not null)
                {
                    _mediaSections.Add((media, mid));
                }

                media = line;
                mid = null;
            }
            else if (media is not null && line.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                mid = line[6..];
            }
            else if (collectViewerCandidates && viewerSrflxAddresses.Count < 50
                && line.StartsWith("a=candidate:", StringComparison.Ordinal)
                && TryParseViewerCandidate(line[2..], out var address, out var type)
                && type == "srflx")
            {
                viewerSrflxAddresses.Add(address!);
            }
        }

        if (media is not null)
        {
            _mediaSections.Add((media, mid));
        }

        return viewerSrflxAddresses;
    }

    private bool TryCollectViewerSrflx(IPAddress address)
    {
        lock (gate)
        {
            if (!_viewerIceConfigured || _fellBackTo is not null || _disposed || _viewerSrflxAddresses.Count >= 50)
            {
                return false;
            }

            return _viewerSrflxAddresses.Add(address);
        }
    }

    private static bool TryBuildCandidateFragment(
        IReadOnlyList<(string Media, string? Mid)> sections, CameraSignal signal, out string fragment)
    {
        fragment = string.Empty;
        if (sections.Count == 0 || !TryParseViewerCandidate(signal.Candidate, out _, out _))
        {
            return false;
        }

        var index = -1;
        if (signal.SdpMid is { } sdpMid)
        {
            for (var sectionIndex = 0; sectionIndex < sections.Count; sectionIndex++)
            {
                if (string.Equals(sections[sectionIndex].Mid, sdpMid, StringComparison.Ordinal))
                {
                    index = sectionIndex;
                    break;
                }
            }
        }
        if (index < 0 && signal.SdpMLineIndex is int lineIndex && lineIndex >= 0 && lineIndex < sections.Count)
        {
            index = lineIndex;
        }

        if (index < 0)
        {
            index = 0;
        }

        fragment = $"{sections[index].Media}\r\na=mid:{index}\r\na={signal.Candidate}\r\n";
        return true;
    }

    private static bool TryParseViewerCandidate(string? candidate, out IPAddress? address, out string? type)
    {
        address = null;
        type = null;
        if (candidate is not { Length: > 0 and <= 1024 }
            || !candidate.StartsWith("candidate:", StringComparison.Ordinal)
            || candidate.Contains('\r') || candidate.Contains('\n'))
        {
            return false;
        }

        var value = candidate[10..];
        var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var typeIndex = Array.IndexOf(fields, "typ");
        if (fields.Length < 8 || typeIndex < 6 || typeIndex + 1 >= fields.Length
            || !IPAddress.TryParse(fields[4], out address)
            || !ushort.TryParse(fields[5], out _)
            || !int.TryParse(fields[1], out _)
            || !uint.TryParse(fields[3], out _)
            || fields[2] is not ("udp" or "tcp"))
        {
            address = null;
            return false;
        }

        type = fields[typeIndex + 1];
        return true;
    }

    private static bool IsSingleBoundedLine(string? candidate) =>
        candidate is { Length: <= 1024 } && candidate.AsSpan().IndexOfAny('\r', '\n') < 0;

    private async Task FallBackAsync(CameraSignal offer, CancellationToken cancellationToken)
    {
        if (!await couldFallBack(cancellationToken).ConfigureAwait(false))
        {
            await EndAsync(CameraEndReason.OutOfResources, "The media server did not accept this viewer", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var opening = await fallback(cancellationToken).ConfigureAwait(false);
        if (opening.Session is not { } direct)
        {
            await EndAsync(
                opening.Reason,
                opening.Detail ?? "The media server did not accept this viewer, and the camera has no other way to answer it",
                cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        logger.LogWarning(
            "The media plane would not answer a viewer on {Path}; the camera keeps the transport it had.", path);

        lock (gate)
        {
            if (!_disposed)
            {
                _fellBackTo = direct;
            }
        }

        if (FellBackTo() is null)
        {
            await Swallow(() => direct.DisposeAsync()).ConfigureAwait(false);
            return;
        }

        try
        {
            await direct.SendAsync(offer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "The camera behind {Path} did not take the viewer's offer.", path);
            await EndAsync(CameraEndReason.Unknown, "The camera did not accept this viewer", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private ICameraWebRtcSession? FellBackTo()
    {
        lock (gate)
        {
            return _fellBackTo;
        }
    }

    private ValueTask EndAsync(CameraEndReason reason, string detail, CancellationToken cancellationToken) =>
        sink.RaiseAsync(new CameraSignal(CameraSignalKind.End, Reason: detail, EndReason: reason), cancellationToken);

    public async ValueTask DisposeAsync()
    {
        RecordNegotiation();
        ICameraWebRtcSession? direct;
        lock (gate)
        {
            _disposed = true;
            direct = _fellBackTo;
            _fellBackTo = null;
        }

        if (direct is not null)
        {
            await Swallow(() => new ValueTask(direct.DisposeAsync().AsTask().WaitAsync(closeDeadline)))
                .ConfigureAwait(false);
        }

        var resource = Interlocked.Exchange(ref _resource, null);
        if (resource is null)
        {
            return;
        }

        LogViewerSessionEnding(logger, path);
        await whep.CloseAsync(resource, CancellationToken.None).ConfigureAwait(false);
    }

    private void RecordNegotiation()
    {
        if (!IsViewerIceConfigured() || Interlocked.Exchange(ref _recorded, 1) != 0)
        {
            return;
        }

        var outcome = Outcome;
        recorder.Record(new ViewerNegotiationRecord(
            startedAt,
            Answered,
            PlaneHasSrflx,
            PlaneHasPublicHost,
            ViewerHasSrflx,
            ViewerNetwork,
            outcome?.Result switch
            {
                ViewerIceResult.Connected => ViewerNegotiationResult.Connected,
                ViewerIceResult.FellBack => ViewerNegotiationResult.FellBack,
                ViewerIceResult.NoFallback => ViewerNegotiationResult.NoFallback,
                _ => ViewerNegotiationResult.Unreported,
            },
            outcome?.Pair,
            outcome?.IceConnected));
    }

    private async ValueTask Swallow(Func<ValueTask> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "A camera behind {Path} failed while its viewer was leaving.", path);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ending a media-plane viewer session on {Path}.")]
    private static partial void LogViewerSessionEnding(ILogger logger, string path);
}
