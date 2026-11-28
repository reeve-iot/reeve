namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal enum ObservationWake { Timer, Signal }

internal enum ObservationRoundKind { None, Full, Dirty }

internal readonly record struct ObservationRoundPlan(ObservationRoundKind Kind, string Cause, IReadOnlyList<Guid> Instances);

internal sealed class ObservationReaderSchedule
{
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);

    internal const int EmptyRoundsBeforeIdle = 8;

    internal const string TimerCause = "timer";
    internal const string HintCause = "hint";
    internal const string BusyCause = "busy";
    internal const string FullReplyCause = "full-reply";
    internal const string RequestedCause = "requested";
    internal const string RetryCause = "retry";

    private static readonly ObservationRoundPlan Nothing = new(ObservationRoundKind.None, string.Empty, []);

    private readonly TimeSpan _poll;
    private readonly TimeSpan _idlePoll;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _dirty = [];
    private bool _fullRequested;
    private bool _fullReply;
    private bool _busy;
    private int _emptyRounds;
    private long? _lastFullAt;
    private TimeSpan _backoff;
    private long _retryAt;

    public ObservationReaderSchedule(ObservationReaderMode mode, TimeSpan pollInterval, TimeSpan idlePollInterval,
        TimeProvider time)
    {
        Mode = mode;
        _poll = pollInterval;
        _idlePoll = idlePollInterval;
        _time = time;
    }

    public ObservationReaderMode Mode { get; }

    public bool Subscribes => Mode != ObservationReaderMode.Polling;

    public bool Busy
    {
        get { lock (_lock) return _busy; }
    }

    public TimeSpan Backoff
    {
        get { lock (_lock) return _backoff; }
    }

    public TimeSpan Sleep()
    {
        lock (_lock)
        {
            TimeSpan left;
            if (Backing) left = _time.GetElapsedTime(_time.GetTimestamp(), _retryAt);
            else if (_fullReply || _lastFullAt is not { } at) return TimeSpan.Zero;
            else left = Interval() - _time.GetElapsedTime(at);
            return left > TimeSpan.Zero ? TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)) : TimeSpan.Zero;
        }
    }

    public bool Hint(Guid instanceId)
    {
        lock (_lock)
        {
            if (!Subscribes || _busy) return false;
            _dirty.Add(instanceId);
            return !Backing;
        }
    }

    public void RequestFull()
    {
        lock (_lock) _fullRequested = true;
    }

    public ObservationRoundPlan Next(ObservationWake wake)
    {
        lock (_lock)
        {
            if (_fullRequested) return Full(RequestedCause);
            if (Backing) return _time.GetTimestamp() >= _retryAt ? Full(RetryCause) : Nothing;
            if (_fullReply) return Full(FullReplyCause);
            var due = _lastFullAt is not { } at || _time.GetElapsedTime(at) >= Interval();
            if (wake == ObservationWake.Timer || due) return Full(_busy ? BusyCause : TimerCause);
            if (_dirty.Count == 0) return Nothing;
            Guid[] dirty = [.. _dirty];
            _dirty.Clear();
            return new ObservationRoundPlan(ObservationRoundKind.Dirty, HintCause, dirty);
        }
    }

    public void Completed(ObservationRoundKind kind, bool succeeded, bool delivered, bool fullReply)
    {
        if (kind == ObservationRoundKind.None) return;
        lock (_lock)
        {
            if (!succeeded)
            {
                _backoff = _backoff <= TimeSpan.Zero ? _poll : _backoff >= MaxBackoff / 2 ? MaxBackoff : _backoff * 2;
                _retryAt = _time.GetTimestamp() + (long)(_backoff.TotalSeconds * _time.TimestampFrequency);
            }
            else if (kind == ObservationRoundKind.Full)
            {
                _backoff = TimeSpan.Zero;
                _lastFullAt = _time.GetTimestamp();
            }

            _fullReply = succeeded && fullReply && !Backing;
            if (succeeded) Adapt(kind, delivered);
        }
    }

    private bool Backing => _backoff > TimeSpan.Zero;

    private ObservationRoundPlan Full(string cause)
    {
        _fullRequested = false;
        _fullReply = false;
        _dirty.Clear();
        return new ObservationRoundPlan(ObservationRoundKind.Full, cause, []);
    }

    private void Adapt(ObservationRoundKind kind, bool delivered)
    {
        if (Mode != ObservationReaderMode.Adaptive) return;
        if (delivered)
        {
            _busy = true;
            _emptyRounds = 0;
            _dirty.Clear();
            return;
        }

        if (!_busy || kind != ObservationRoundKind.Full || ++_emptyRounds < EmptyRoundsBeforeIdle) return;
        _busy = false;
    }

    private TimeSpan Interval() => Mode == ObservationReaderMode.Polling || _busy ? _poll : _idlePoll;
}
